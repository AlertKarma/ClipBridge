using System.Runtime.InteropServices;
using System.Text;

namespace ClipBridge.Core;

public enum ClipboardReadKind
{
    PlainText,
    NonPlain,
    Empty,
    Busy,
    Error,
}

public sealed record ClipboardReadResult(ClipboardReadKind Kind, string? Text, uint Sequence, int FormatCount, string Reason = "")
{
    /// <summary>Format ids/names for diagnostics (never clipboard content).</summary>
    public string FormatSummary { get; init; } = string.Empty;
}

public sealed record ClipboardWriteResult(bool Ok, uint Sequence, string Reason = "");

/// <summary>
/// Windows clipboard access. Only CF_UNICODETEXT is written; reads require a plain-text-only format set.
/// All operations are short and callers serialize them on the UI thread.
/// </summary>
public static class ClipboardNative
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private static readonly UnicodeEncoding StrictUtf16 = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly int[] OpenDelaysMs = { 0, 20, 40, 80, 160, 320 };

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClipboardFormatNameW(uint format, StringBuilder lpszFormatName, int cchMaxCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    public static uint Sequence => GetClipboardSequenceNumber();

    public static bool IsOwnProcessForeground()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    public static ClipboardReadResult ReadPlainText()
    {
        if (!TryOpenWithRetry()) return new ClipboardReadResult(ClipboardReadKind.Busy, null, Sequence, 0, "clipboard_busy");
        try
        {
            var formats = new List<int>();
            var formatNames = new Dictionary<int, string>();
            uint current = 0;
            while ((current = EnumClipboardFormats(current)) != 0)
            {
                var id = unchecked((int)current);
                formats.Add(id);
                if (id >= 0xC000)
                {
                    var sb = new StringBuilder(256);
                    if (GetClipboardFormatNameW(current, sb, sb.Capacity) > 0) formatNames[id] = sb.ToString();
                }
            }

            if (formats.Count == 0)
                return new ClipboardReadResult(ClipboardReadKind.Empty, null, Sequence, 0, "empty");
            if (!ClipboardFormatPolicy.HasUnicodeText(formats) ||
                !ClipboardFormatPolicy.IsPlainTextOnly(formats, id => formatNames.TryGetValue(id, out var name) ? name : null))
                return new ClipboardReadResult(ClipboardReadKind.NonPlain, null, Sequence, formats.Count, "non_plain_text")
                {
                    FormatSummary = ClipboardFormatPolicy.Describe(formats, id => formatNames.TryGetValue(id, out var name) ? name : null),
                };

            var handle = GetClipboardData(CfUnicodeText);
            if (handle == IntPtr.Zero)
                return new ClipboardReadResult(ClipboardReadKind.Empty, null, Sequence, formats.Count, "no_unicode_text");

            var size = GlobalSize(handle).ToUInt64();
            if (size < 2 || size > 4 * 1024 * 1024)
                return new ClipboardReadResult(ClipboardReadKind.PlainText, null, Sequence, formats.Count, size > 4 * 1024 * 1024 ? "oversize" : "empty");

            var pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero)
                return new ClipboardReadResult(ClipboardReadKind.Error, null, Sequence, formats.Count, "global_lock_failed");
            try
            {
                var byteCount = checked((int)Math.Min(size, int.MaxValue));
                var bytes = new byte[byteCount];
                Marshal.Copy(pointer, bytes, 0, byteCount);
                var chars = new char[byteCount / 2];
                var charCount = 0;
                for (var i = 0; i + 1 < byteCount; i += 2)
                {
                    var ch = (char)(bytes[i] | (bytes[i + 1] << 8));
                    if (ch == '\0') break;
                    chars[charCount++] = ch;
                }

                string text;
                try { text = new string(chars, 0, charCount); }
                catch (ArgumentException)
                {
                    return new ClipboardReadResult(ClipboardReadKind.Error, null, Sequence, formats.Count, "invalid_unicode");
                }
                // Validate strict UTF-16 -> UTF-8 conversion (reject unpaired surrogates).
                try { _ = StrictUtf16.GetByteCount(text); }
                catch (EncoderFallbackException)
                {
                    return new ClipboardReadResult(ClipboardReadKind.Error, null, Sequence, formats.Count, "invalid_unicode");
                }
                return new ClipboardReadResult(ClipboardReadKind.PlainText, text, Sequence, formats.Count);
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static ClipboardWriteResult WritePlainText(string text, uint expectedSequence)
    {
        if (text is null) return new ClipboardWriteResult(false, Sequence, "null_text");
        if (text.IndexOf('\0') >= 0) return new ClipboardWriteResult(false, Sequence, "nul_text");
        if (text.Length > 1024 * 1024) return new ClipboardWriteResult(false, Sequence, "too_large");

        foreach (var delay in new[] { 0, 25, 50, 100, 200 })
        {
            if (delay > 0) Thread.Sleep(delay);
            if (GetClipboardSequenceNumber() != expectedSequence)
                return new ClipboardWriteResult(false, GetClipboardSequenceNumber(), "sequence_changed");
            if (!OpenClipboard(IntPtr.Zero)) continue;
            try
            {
                if (GetClipboardSequenceNumber() != expectedSequence)
                    return new ClipboardWriteResult(false, GetClipboardSequenceNumber(), "sequence_changed");

                var bytes = (text.Length + 1) * 2;
                var memory = GlobalAlloc(GmemMoveable, (UIntPtr)(uint)bytes);
                if (memory == IntPtr.Zero) return new ClipboardWriteResult(false, Sequence, "alloc_failed");
                var pointer = GlobalLock(memory);
                if (pointer == IntPtr.Zero)
                {
                    GlobalFree(memory);
                    return new ClipboardWriteResult(false, Sequence, "global_lock_failed");
                }
                try
                {
                    Marshal.Copy(text.ToCharArray(), 0, pointer, text.Length);
                    Marshal.WriteInt16(pointer, text.Length * 2, 0);
                }
                finally
                {
                    GlobalUnlock(memory);
                }

                if (!EmptyClipboard())
                {
                    GlobalFree(memory);
                    return new ClipboardWriteResult(false, Sequence, "empty_failed");
                }
                if (SetClipboardData(CfUnicodeText, memory) == IntPtr.Zero)
                {
                    GlobalFree(memory);
                    return new ClipboardWriteResult(false, Sequence, "set_failed");
                }
                // Ownership of memory passed to the clipboard.
            }
            finally
            {
                CloseClipboard();
            }

            var newSequence = GetClipboardSequenceNumber();
            var verify = ReadPlainText();
            if (verify.Kind == ClipboardReadKind.PlainText && string.Equals(verify.Text, text, StringComparison.Ordinal))
                return new ClipboardWriteResult(true, newSequence, "ok");
            return new ClipboardWriteResult(false, newSequence, "verify_failed");
        }
        return new ClipboardWriteResult(false, Sequence, "clipboard_busy");
    }

    private static bool TryOpenWithRetry()
    {
        foreach (var delay in OpenDelaysMs)
        {
            if (delay > 0) Thread.Sleep(delay);
            if (OpenClipboard(IntPtr.Zero)) return true;
        }
        return false;
    }
}