namespace DdcBright;

public sealed record LightingScene(
    string Id,
    string Name,
    int Brightness,
    int ColorTempKelvin,
    bool IsBuiltIn = false,
    int? DefaultLampBrightness = null);

public static class LightingScenes
{
    public static readonly IReadOnlyList<LightingScene> BuiltIn =
    [
        new("day", "Day", 85, DisplayGamma.NeutralColorTempKelvin, IsBuiltIn: true, DefaultLampBrightness: 0),
        new("reading", "Reading", 55, 4200, IsBuiltIn: true, DefaultLampBrightness: 70),
        new("night", "Night", 15, 3200, IsBuiltIn: true, DefaultLampBrightness: 25),
        new("cinema", "Cinema", 45, DisplayGamma.NeutralColorTempKelvin, IsBuiltIn: true, DefaultLampBrightness: 0),
    ];

    public static LightingScene? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        foreach (var scene in BuiltIn)
        {
            if (string.Equals(scene.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                return scene;
        }

        return null;
    }
}
