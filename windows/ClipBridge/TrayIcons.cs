using System.Drawing;
using System.Reflection;

namespace ClipBridge;

internal enum TrayIconState
{
    Connected,
    Paused,
    Unconfigured,
    Error,
}

internal static class TrayIcons
{
    private const string ResourcePrefix = "ClipBridge.Icons.";

    private static readonly Lazy<Icon> Connected = new(() => Load("clipbridge-connected.ico", SystemInformation.SmallIconSize));
    private static readonly Lazy<Icon> Paused = new(() => Load("clipbridge-paused.ico", SystemInformation.SmallIconSize));
    private static readonly Lazy<Icon> Unconfigured = new(() => Load("clipbridge-unconfigured.ico", SystemInformation.SmallIconSize));
    private static readonly Lazy<Icon> Error = new(() => Load("clipbridge-error.ico", SystemInformation.SmallIconSize));
    private static readonly Lazy<Icon> AppIconLazy = new(() => Load("clipbridge-connected.ico", SystemInformation.IconSize));

    internal static TrayIconState Resolve(bool configured, bool paused, bool error)
    {
        if (!configured) return TrayIconState.Unconfigured;
        if (paused) return TrayIconState.Paused;
        if (error) return TrayIconState.Error;
        return TrayIconState.Connected;
    }

    internal static Icon Get(TrayIconState state) => state switch
    {
        TrayIconState.Connected => Connected.Value,
        TrayIconState.Paused => Paused.Value,
        TrayIconState.Unconfigured => Unconfigured.Value,
        TrayIconState.Error => Error.Value,
        _ => Connected.Value,
    };

    internal static Icon CreateAppIcon() => (Icon)AppIconLazy.Value.Clone();

    private static Icon Load(string fileName, Size size)
    {
        var assembly = typeof(TrayIcons).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourcePrefix + fileName)
            ?? throw new InvalidOperationException("Missing embedded icon resource: " + fileName);
        return new Icon(stream, size);
    }
}