namespace SmpHairTool;

/// <summary>
/// The hair an NPC gets from its race. An NPC record that lists no hair head part wears the default hair its race has for its sex, and
/// that hair is baked into the NPC's face like a listed one, so every pass that asks "who wears this hair" has to count it.
/// </summary>
internal sealed class RaceHair
{
    private const uint HairType = 3;

    private readonly Dictionary<(string, uint), uint> _types = [];
    private readonly Dictionary<(string, uint), (List<(string, uint)> Male, List<(string, uint)> Female)> _races = [];

    /// <summary>Takes one HDPT or RACE record, others are ignored. Plugins are read in load order: the last copy wins.</summary>
    public void Read(EspFile f, EspRecord r)
    {
        (string, uint) Key(uint id) => (f.Owner(id).ToLowerInvariant(), id & 0xFFFFFF);
        if (r.Type == "HDPT")
        {
            _types[Key(r.FormId)] = r.Subs.FirstOrDefault(s => s.Type == "PNAM" && s.Data.Length == 4)?.U32 ?? 0;
            return;
        }
        if (r.Type != "RACE") return;
        // Head data: NAM0, then an empty MNAM or FNAM, then that sex's HEAD entries.
        List<(string, uint)> male = [], female = [];
        List<(string, uint)>? sex = null;
        bool head = false;
        foreach (var s in r.Subs)
        {
            if (s.Type == "NAM0") head = true;
            else if (head && s.Data.Length == 0 && s.Type == "MNAM") sex = male;
            else if (head && s.Data.Length == 0 && s.Type == "FNAM") sex = female;
            else if (s.Type == "HEAD" && s.Data.Length == 4) sex?.Add(Key(s.U32));
        }
        _races[Key(r.FormId)] = (male, female);
    }

    /// <summary>
    /// The default hair to count for an NPC on top of its listed head parts: empty when it lists a hair of its own, takes its face from a
    /// template (the template is counted itself) or has no baked face (the game builds that head at runtime, so nothing can mismatch).
    /// </summary>
    public List<(string, uint)> Unlisted(bool traitsFromTemplate, (string, uint)? race, bool female, IReadOnlyCollection<(string, uint)> listed,
                                         string origin, uint localId, NpcFaces.FaceFinder faces)
    {
        if (traitsFromTemplate || race is not { } rc || !_races.TryGetValue((rc.Item1.ToLowerInvariant(), rc.Item2), out var defaults)) return [];
        if (listed.Any(p => _types.GetValueOrDefault(p) == HairType)) return [];
        var hair = (female ? defaults.Female : defaults.Male).Where(p => _types.GetValueOrDefault(p) == HairType).ToList();
        return hair.Count > 0 && faces.Has(origin, $"00{localId:X6}.nif") ? hair : [];
    }
}
