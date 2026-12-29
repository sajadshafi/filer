using System.Text;

namespace Filer.Desktop.Protocol;

/// <summary>Rules for transfer-relative paths. The same rules apply whatever the receiving OS is.</summary>
public static class WirePath
{
    private const string ForbiddenCharacters = "\\:*?\"<>|";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Returns the path components, or throws <c>unsafe_path</c>.</summary>
    public static string[] Parse(string path)
    {
        if (ByteCount(path) is < 1 or > ProtocolLimits.MaxPathBytes)
            throw Unsafe("Path length is out of range.");
        var components = path.Split('/');
        if (components.Length > ProtocolLimits.MaxPathDepth)
            throw Unsafe("Path is nested too deeply.");
        foreach (var component in components)
            ValidateComponent(component);
        // Last, because normalization throws on the noncharacters rejected above.
        if (!path.IsNormalized(NormalizationForm.FormC))
            throw Unsafe("Path is not NFC-normalized.");
        return components;
    }

    /// <summary>Key under which two paths would land on the same file on a case-insensitive filesystem.</summary>
    public static string CollisionKey(string path) =>
        path.Normalize(NormalizationForm.FormC).ToUpperInvariant();

    /// <summary>Turns a local file name into a valid wire component. Used by senders only.</summary>
    public static string SanitizeComponent(string name)
    {
        var builder = new StringBuilder();
        foreach (var rune in name.EnumerateRunes()) // Unpaired surrogates become U+FFFD.
            builder.Append(IsForbidden(rune) || rune.Value == '/' ? "_" : rune.ToString());
        var result = builder.ToString().Normalize(NormalizationForm.FormC).TrimEnd('.', ' ');
        if (result.Length == 0)
            result = "_";
        if (IsReservedName(result))
            result = "_" + result;
        if (ByteCount(result) <= ProtocolLimits.MaxPathComponentBytes)
            return result;

        var extension = Path.GetExtension(result);
        if (ByteCount(extension) > 32)
            extension = "";
        var stem = result[..^extension.Length].EnumerateRunes().ToList();
        while (stem.Sum(r => r.Utf8SequenceLength) + ByteCount(extension) > ProtocolLimits.MaxPathComponentBytes)
            stem.RemoveAt(stem.Count - 1);
        return (string.Concat(stem).TrimEnd('.', ' ') + extension).Normalize(NormalizationForm.FormC);
    }

    private static void ValidateComponent(string component)
    {
        if (component.Length == 0 || component is "." or "..")
            throw Unsafe("Path has an empty or relative component.");
        if (ByteCount(component) > ProtocolLimits.MaxPathComponentBytes)
            throw Unsafe("Path component is too long.");
        if (component[^1] is '.' or ' ')
            throw Unsafe("Path component ends with a dot or space.");
        foreach (var rune in component.EnumerateRunes())
        {
            if (IsForbidden(rune))
                throw Unsafe("Path contains a forbidden character.");
        }

        if (IsReservedName(component))
            throw Unsafe("Path uses a reserved name.");
    }

    private static bool IsForbidden(Rune rune) => rune.Value
        is < 0x20 or (>= 0x7F and <= 0x9F)
        or 0x200E or 0x200F or (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069) // bidi spoofing
        or (>= 0xFDD0 and <= 0xFDEF) || (rune.Value & 0xFFFE) == 0xFFFE // noncharacters
        || (rune.IsAscii && ForbiddenCharacters.Contains((char)rune.Value));

    private static bool IsReservedName(string component)
    {
        var stem = component.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            return true;
        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                    stem.StartsWith("LPT", StringComparison.Ordinal))
            && stem[3] is (>= '0' and <= '9') or '\u00B9' or '\u00B2' or '\u00B3';
    }

    private static int ByteCount(string value)
    {
        try
        {
            return StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException ex)
        {
            throw new FilerException(ErrorCodes.UnsafePath, "Path is not valid Unicode.", ex);
        }
    }

    private static FilerException Unsafe(string message) => new(ErrorCodes.UnsafePath, message);
}
