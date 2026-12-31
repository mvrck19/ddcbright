using System.Globalization;

namespace DdcBright;

internal sealed record MonitorCapabilities(
    string RawString,
    IReadOnlyDictionary<byte, IReadOnlyList<byte>> VcpFeatures)
{
    public bool SupportsBrightness => VcpFeatures.ContainsKey(MonitorControl.VcpCodeBrightness);
    public bool SupportsContrast => VcpFeatures.ContainsKey(MonitorControl.VcpCodeContrast);
    public bool SupportsColorPreset => VcpFeatures.ContainsKey(MonitorControl.VcpCodeColorPreset);
    public bool SupportsRgbGain =>
        VcpFeatures.ContainsKey(MonitorControl.VcpCodeRedGain)
        && VcpFeatures.ContainsKey(MonitorControl.VcpCodeGreenGain)
        && VcpFeatures.ContainsKey(MonitorControl.VcpCodeBlueGain);
    public bool SupportsInputSource => VcpFeatures.ContainsKey(MonitorControl.VcpCodeInputSource);
    public bool SupportsPowerMode => VcpFeatures.ContainsKey(MonitorControl.VcpCodePowerMode);
    public bool SupportsDisplayMode => VcpFeatures.ContainsKey(MonitorControl.VcpCodeDisplayMode);
}

/// <summary>
/// Fault-tolerant parser for VESA MCCS DDC/CI capabilities strings returned
/// by dxva2.dll CapabilitiesRequestAndCapabilitiesReply.
/// </summary>
internal static class VcpCapabilities
{
    internal static MonitorCapabilities Parse(string? raw)
    {
        var features = new Dictionary<byte, IReadOnlyList<byte>>();
        if (string.IsNullOrWhiteSpace(raw))
            return new MonitorCapabilities(raw ?? string.Empty, features);

        var vcpStart = FindVcpSectionStart(raw);
        if (vcpStart < 0)
            return new MonitorCapabilities(raw, features);

        var vcpEnd = FindMatchingParen(raw, vcpStart);
        if (vcpEnd < 0)
            return new MonitorCapabilities(raw, features);

        var body = raw.AsSpan(vcpStart + 1, vcpEnd - vcpStart - 1);
        var i = 0;
        while (i < body.Length)
        {
            while (i < body.Length && char.IsWhiteSpace(body[i]))
                i++;
            if (i >= body.Length)
                break;

            if (body[i] == '(')
            {
                var close = FindMatchingParen(body, i);
                i = close < 0 ? body.Length : close + 1;
                continue;
            }

            if (body[i] == ')')
            {
                i++;
                continue;
            }

            var tokenStart = i;
            while (i < body.Length && !char.IsWhiteSpace(body[i]) && body[i] is not '(' and not ')')
                i++;
            var token = body[tokenStart..i];

            if (!byte.TryParse(token, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
                continue;

            while (i < body.Length && char.IsWhiteSpace(body[i]))
                i++;

            var values = new List<byte>();
            if (i < body.Length && body[i] == '(')
            {
                var close = FindMatchingParen(body, i);
                if (close > i)
                {
                    var valSpan = body[(i + 1)..close];
                    ParseHexBytes(valSpan, values);
                    i = close + 1;
                }
                else
                {
                    i = body.Length;
                }
            }

            features[code] = values;
        }

        return new MonitorCapabilities(raw, features);
    }

    private static int FindVcpSectionStart(string raw)
    {
        var searchFrom = 0;
        while (searchFrom < raw.Length)
        {
            var idx = raw.IndexOf("vcp(", searchFrom, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return -1;

            if (idx == 0 || char.IsWhiteSpace(raw[idx - 1]) || raw[idx - 1] is '(' or ')')
                return idx + 3;

            searchFrom = idx + 4;
        }

        return -1;
    }

    private static int FindMatchingParen(string text, int openIndex) =>
        FindMatchingParen(text.AsSpan(), openIndex);

    private static int FindMatchingParen(ReadOnlySpan<char> text, int openIndex)
    {
        var depth = 0;
        for (var i = openIndex; i < text.Length; i++)
        {
            if (text[i] == '(')
                depth++;
            else if (text[i] == ')')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }

        return -1;
    }

    private static void ParseHexBytes(ReadOnlySpan<char> span, List<byte> output)
    {
        var i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && char.IsWhiteSpace(span[i]))
                i++;
            var start = i;
            while (i < span.Length && !char.IsWhiteSpace(span[i]))
                i++;
            if (i > start
                && byte.TryParse(span[start..i], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var val))
            {
                output.Add(val);
            }
        }
    }
}
