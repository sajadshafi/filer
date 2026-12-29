using System.Text;

namespace Filer.Desktop.Transport;

/// <summary>DNS-SD naming shared by the platform advertisers.</summary>
public static class DnsSd
{
    public const string ServiceType = "_filer._tcp";

    /// <summary>A single DNS label: no dots or escapes, at most 63 UTF-8 bytes.</summary>
    internal static string InstanceLabel(string name)
    {
        var builder = new StringBuilder();
        var bytes = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            var safe = rune.Value is '.' or '\\' || Rune.IsControl(rune) ? new Rune(' ') : rune;
            if ((bytes += safe.Utf8SequenceLength) > 63)
                break;
            builder.Append(safe);
        }

        var label = builder.ToString().Trim();
        return label.Length == 0 ? "Filer" : label;
    }
}
