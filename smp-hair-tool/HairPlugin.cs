namespace SmpHairTool;

/// <summary>
/// Builds the output plugin, KS style: the colliders become their own head parts (single-shape NIFs flagged
/// "extra part"), and every converted hair's HDPT record is overridden to list them as extra parts. Overrides
/// start from the winning version of each record in the load order, so changes from other plugins are kept.
/// </summary>
internal static class HairPlugin
{
    public const string PluginName = "SMP Hair Auto.esp";

    /// <summary>Base game masters the game loads before plugins.txt (not listed there).</summary>
    internal static readonly string[] Implicit = ["Skyrim.esm", "Update.esm", "Dawnguard.esm", "HearthFires.esm", "Dragonborn.esm"];

    /// <summary>HDPT subrecords that hold form IDs (and so need remapping to this plugin's masters).</summary>
    private static readonly HashSet<string> FormIdSubs = ["HNAM", "TNAM", "CNAM", "RNAM"];

    /// <summary>Skyrim.esm "HeadPartsAllRacesMinusBeast" form list, which KS also uses for its collider parts.</summary>
    private const uint AllRacesMinusBeast = 0x0A803F;

    private const byte Playable = 0x01, Male = 0x02, Female = 0x04, ExtraPart = 0x08;

    public sealed record Result(string Path, List<string> Overridden, List<string> Notes);


    /// <param name="hairs">Converted main hair mesh path (meshes\...) -> the collider head parts to attach to it.</param>
    /// <param name="available">Every collider head part of this setup, to resolve the colliders of hairs kept from an
    /// earlier run's plugin.</param>
    /// <param name="npcSafe">Hair records (origin plugin lower-case, local form ID) worn by NPCs whose baked faces this tool patched to
    /// match (see <see cref="NpcFaces"/>): they get the colliders too. Every other hair an NPC wears stays untouched.</param>
    public static Result Build(ModSource src, IReadOnlyDictionary<string, List<ColliderBuilder.ColliderNif>> hairs, string outMod,
        IReadOnlyList<ColliderBuilder.ColliderNif>? available = null, IReadOnlySet<(string, uint)>? npcSafe = null)
    {
        var notes = new List<string>();
        var order = LoadOrder(src);
        var files = PluginFiles(src);
        var wanted = hairs.ToDictionary(kv => HeadPartIndex.Norm(kv.Key), kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        KeepEarlierHairs(Path.Combine(outMod, PluginName), wanted, hairs.Values.SelectMany(v => v).Concat(available ?? []).ToList(), notes);
        var colliders = wanted.Values.SelectMany(v => v).DistinctBy(c => c.MeshRel).OrderBy(c => c.Level).ThenBy(c => c.MeshRel).ToList();

        // Winning version of every HDPT record, keyed by (origin plugin, local form ID).
        var winning = new Dictionary<(string, uint), (EspRecord Rec, EspFile File)>();
        // Head parts any NPC wears (NPC_ PNAM or its race's default hair, keyed like winning): NPC faces are pre-baked (FaceGen), and an extra part added
        // to a head part an NPC wears makes the game build that NPC's head at runtime instead (dark face, hair textures lost).
        var npcWorn = new HashSet<(string, uint)>();
        // NPC and outfit records (winning), to find the outfit an NPC that gets a wig wears: the wig is added to a copy of it.
        var npcRecs = new Dictionary<(string, uint), (EspRecord Rec, EspFile File)>();
        var otfts = new Dictionary<(string, uint), (EspRecord Rec, EspFile File)>();
        var raceHair = new RaceHair();
        // The base game masters are always loaded, even though plugins.txt does not list them (vanilla hair lives there).
        foreach (var name in Implicit.Concat(order).Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !n.Equals(PluginName, StringComparison.OrdinalIgnoreCase)))
        {
            if (!files.TryGetValue(name, out var pluginPath)) continue;
            EspFile f;
            try { f = EspFile.Read(pluginPath, "HDPT", "NPC_", "OTFT", "RACE"); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException) { notes.Add($"could not read {name}: {ex.Message}"); continue; }
            foreach (var r in f.Records)
            {
                raceHair.Read(f, r);
                if (r.Type == "RACE") continue;
                if (r.Type == "HDPT") winning[(f.Owner(r.FormId).ToLowerInvariant(), r.FormId & 0xFFFFFF)] = (r, f);
                else if (r.Type == "OTFT") otfts[(f.Owner(r.FormId).ToLowerInvariant(), r.FormId & 0xFFFFFF)] = (r, f);
                else
                {
                    npcRecs[(f.Owner(r.FormId).ToLowerInvariant(), r.FormId & 0xFFFFFF)] = (r, f);
                    foreach (var s in r.Subs.Where(s => s.Type == "PNAM" && s.Data.Length == 4)) npcWorn.Add((f.Owner(s.U32).ToLowerInvariant(), s.U32 & 0xFFFFFF));
                }
            }
        }

        // NPCs that list no hair wear their race's default one.
        var faces = new NpcFaces.FaceFinder(src, outMod);
        foreach (var (key, (rec, file)) in npcRecs)
        {
            var acbs = rec.Subs.FirstOrDefault(s => s.Type == "ACBS");
            var tplt = rec.Subs.FirstOrDefault(s => s.Type == "TPLT");
            var rnam = rec.Subs.FirstOrDefault(s => s.Type == "RNAM" && s.Data.Length == 4);
            bool traits = tplt is { Data.Length: >= 4 } && acbs is { Data.Length: >= 20 } && (BitConverter.ToUInt16(acbs.Data, 18) & 1) != 0 && tplt.U32 != 0;
            var listed = rec.Subs.Where(s => s.Type == "PNAM" && s.Data.Length == 4).Select(s => (file.Owner(s.U32).ToLowerInvariant(), s.U32 & 0xFFFFFF)).ToList();
            npcWorn.UnionWith(raceHair.Unlisted(traits, rnam == null ? null : (file.Owner(rnam.U32), rnam.U32 & 0xFFFFFF),
                acbs is { Data.Length: >= 4 } && (acbs.Data[0] & 1) != 0, listed, file.Owner(rec.FormId), key.Item2, faces));
        }

        // Extra parts of a worn head part (a hairline) are worn too: adding colliders to one makes the NPC's head build at runtime as well.
        var wornExtras = new HashSet<(string, uint)>();
        foreach (var key in npcWorn)
            if (winning.TryGetValue(key, out var w))
                foreach (var s in w.Rec.Subs.Where(s => s.Type == "HNAM" && s.Data.Length == 4))
                    wornExtras.Add((w.File.Owner(s.U32).ToLowerInvariant(), s.U32 & 0xFFFFFF));
        var matching = winning
            .Where(kv => kv.Value.Rec.Model is { } m && wanted.ContainsKey(HeadPartIndex.Norm(m)))
            .OrderBy(kv => kv.Key.Item1).ThenBy(kv => kv.Key.Item2)
            .ToList();
        // Hairs an NPC wears are left alone (no override, no colliders): their meshes still get physics on the player.
        // ...unless every NPC wearing one has a baked face patched to match (npcSafe).
        bool Left(KeyValuePair<(string, uint), (EspRecord Rec, EspFile File)> kv) =>
            wornExtras.Contains(kv.Key) || (npcWorn.Contains(kv.Key) && npcSafe?.Contains(kv.Key) != true);
        var skipped = matching.Where(Left).ToList();
        var targets = matching.Where(kv => !Left(kv)).ToList();
        var asExtra = skipped.Where(kv => wornExtras.Contains(kv.Key)).ToList();
        var asWorn = skipped.Except(asExtra).ToList();
        string Names(List<KeyValuePair<(string, uint), (EspRecord Rec, EspFile File)>> l) =>
            string.Join(", ", l.Take(8).Select(kv => kv.Value.Rec.EditorId)) + (l.Count > 8 ? ", ..." : "");
        if (asWorn.Count > 0)
            notes.Add($"{asWorn.Count} converted hair(s) are worn by NPCs whose faces were not patched: no colliders added to them, so NPC faces stay as baked " +
                      $"(their physics works on your character, without collision): {Names(asWorn)}");
        if (asExtra.Count > 0)
            notes.Add($"{asExtra.Count} converted head part(s) are extra parts of a head part NPCs wear: no colliders added to them (an NPC's baked face lists exactly its own parts): {Names(asExtra)}");
        // Masters: Skyrim.esm (form list), each record's origin, and every plugin its form IDs point into.
        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Skyrim.esm" };
        foreach (var (key, (rec, file)) in targets)
        {
            needed.Add(file.Owner(rec.FormId));
            foreach (var s in rec.Subs.Where(s => FormIdSubs.Contains(s.Type) && s.Data.Length == 4))
                needed.Add(file.Owner(s.U32));
        }
        var ube = Ube.PluginLists(src, colliders);
        if (ube != null) needed.UnionWith(ube.Masters);
        // Wigs (the optional NPC wig output): the races of their wearers need to be masters of the plugin too.
        var wigs = Wigs.Load(outMod);
        foreach (var w in wigs) foreach (var r in w.Races) needed.Add(Wigs.Parse(r).Plugin);
        // The NPCs of each wig, grouped by the default outfit they really wear (own record, or the template's when the NPC uses its inventory).
        // Resolved: the outfit (null: the NPC has none, so a wig-only outfit strips nothing). Unresolved: the template chain leaves the NPC records
        // (a leveled NPC) or the outfit record is missing: such an NPC gets no wig, because a wig-only outfit could strip its clothes.
        ((string, uint)? Outfit, bool Unresolved) EffectiveOutfit((string, uint) npc)
        {
            var seen = new HashSet<(string, uint)>();
            while (seen.Add(npc) && npcRecs.TryGetValue(npc, out var n))
            {
                var acbs = n.Rec.Subs.FirstOrDefault(x => x.Type == "ACBS");
                var tplt = n.Rec.Subs.FirstOrDefault(x => x.Type == "TPLT");
                bool useInventory = acbs is { Data.Length: >= 20 } && (BitConverter.ToUInt16(acbs.Data, 18) & 0x100) != 0 && tplt is { Data.Length: >= 4 } && tplt.U32 != 0;
                if (!useInventory)
                {
                    var d = n.Rec.Subs.FirstOrDefault(x => x.Type == "DOFT");
                    if (d is not { Data.Length: 4 } || d.U32 == 0) return (null, false);
                    var key = (n.File.Owner(d.U32).ToLowerInvariant(), d.U32 & 0xFFFFFF);
                    return otfts.ContainsKey(key) ? (key, false) : (null, true);
                }
                npc = (n.File.Owner(tplt!.U32).ToLowerInvariant(), tplt.U32 & 0xFFFFFF);
            }
            return (null, true);
        }
        int noWig = 0;
        var wigGroups = new List<(Wig Wig, (string, uint)? Outfit, List<string> Npcs)>();
        foreach (var w in wigs.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
            foreach (var g in w.Npcs.GroupBy(n => { var (pl, id) = Wigs.Parse(n); return EffectiveOutfit((pl.ToLowerInvariant(), id)); }))
            {
                if (g.Key.Unresolved) { noWig += g.Count(); continue; }
                wigGroups.Add((w, g.Key.Outfit, g.ToList()));
            }
        if (noWig > 0) notes.Add($"{noWig} NPC(s) get no wig: their outfit could not be found (it comes from a template or an outfit record this tool cannot read), and a wig-only outfit could strip their clothes");
        foreach (var ok in wigGroups.Select(g => g.Outfit).Where(o => o != null).Select(o => o!.Value).Distinct())
            if (otfts.TryGetValue(ok, out var ot))
                foreach (var inam in ot.Rec.Subs.Where(x => x.Type == "INAM"))
                    for (int i = 0; i + 4 <= inam.Data.Length; i += 4) needed.Add(ot.File.Owner(BitConverter.ToUInt32(inam.Data, i)));
        var loadIndex = Implicit.Concat(order).Select((n, i) => (n, i))
            .GroupBy(x => x.n, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().i, StringComparer.OrdinalIgnoreCase);
        var masters = needed.OrderBy(m => loadIndex.GetValueOrDefault(m, int.MaxValue)).ThenBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
        uint Remap(EspFile file, uint id) =>
            ((uint)masters.FindIndex(m => m.Equals(file.Owner(id), StringComparison.OrdinalIgnoreCase)) << 24) | (id & 0xFFFFFF);
        uint self = (uint)masters.Count << 24;
        uint skyrim = (uint)masters.FindIndex(m => m.Equals("Skyrim.esm", StringComparison.OrdinalIgnoreCase)) << 24;

        var records = new List<EspRecord>();
        var colliderIds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        var maleIds = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        // Record IDs are kept between builds (a save remembers them): a record gets the ID it had last time, a new one the next free ID.
        var ids = IdMap.Load(outMod);
        if (ube != null) records.AddRange(ube.Records(masters, self, ids, ""));
        EspRecord Collider(uint id, string name, string mesh, byte flags, uint? races = null) => new()
        {
            Type = "HDPT", FormId = id,
            Subs =
            [
                // Editor ID = the shape name the hair XML uses (FSMP names head part geometry by editor ID).
                new("EDID", EspWriter.Z(name)),
                new("FULL", EspWriter.Z(name)),
                new("MODL", EspWriter.Z(mesh)),
                new("DATA", [flags]),
                new("PNAM", BitConverter.GetBytes(0u)), // Misc
                new("RNAM", BitConverter.GetBytes(races ?? skyrim | AllRacesMinusBeast)),
            ],
        };
        // Female head parts, flagged like KS's VirtualHead (playable, female, extra part).
        foreach (var c in colliders.Where(c => !c.MaleOnly))
        {
            uint id = self | ids.Get($"HDPT|female|{c.MeshRel}");
            colliderIds[c.MeshRel] = id;
            records.Add(Collider(id, c.Declaration.Shape, c.MeshRel, Playable | Female | ExtraPart, ube?.RacesOf(c, skyrim | AllRacesMinusBeast)));
        }
        // Colliders for both sexes get a male head part on the same NIF too (after the female ones, so earlier IDs stay).
        foreach (var c in colliders.Where(c => !c.FemaleOnly))
        {
            uint id = self | ids.Get($"HDPT|male|{c.MeshRel}");
            maleIds[c.MeshRel] = id;
            if (c.MaleOnly) colliderIds[c.MeshRel] = id; // its only head part, under its own name
            records.Add(Collider(id, c.MaleOnly ? c.Declaration.Shape : ColliderBuilder.MaleShape(c.Declaration.Shape), c.MeshRel, Playable | Male | ExtraPart));
        }

        // Wigs: one armor (slots 31 + 41) per wig, with one armor addon per converted mesh, and one outfit per outfit its NPCs wear: that
        // outfit's items plus the wig, so the wig is worn without the NPC losing its clothes. The SPID file written below hands the outfits out.
        var wigOutfits = new List<(Wig Wig, uint OutfitId, List<string> Npcs)>();
        var wigCount = 0;
        uint Master(string plugin) => (uint)masters.FindIndex(m => m.Equals(plugin, StringComparison.OrdinalIgnoreCase)) << 24;
        foreach (var w in wigs.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
        {
            var races = w.Races.Select(Wigs.Parse).Select(r => Master(r.Plugin) | (r.Id & 0xFFFFFF)).ToList();
            var addons = new List<uint>();
            for (int i = 0; i < w.Meshes.Count; i++)
            {
                uint aid = self | ids.Get($"ARMA|{w.Name}|{w.Meshes[i]}");
                records.Add(Wigs.Addon(aid, i == 0 ? w.Name + "AA" : $"{w.Name}AA{i}", w.Meshes[i], skyrim | 0x19, races));
                addons.Add(aid);
            }
            uint armor = self | ids.Get($"ARMO|{w.Name}");
            records.Add(Wigs.Armor(armor, w.Name, w.Display, skyrim | 0x19, addons));
            int k = 0;
            foreach (var g in wigGroups.Where(g => ReferenceEquals(g.Wig, w)))
            {
                var items = new List<byte>();
                if (g.Outfit is { } ok && otfts.TryGetValue(ok, out var ot))
                    foreach (var inam in ot.Rec.Subs.Where(x => x.Type == "INAM"))
                        for (int i = 0; i + 4 <= inam.Data.Length; i += 4) items.AddRange(BitConverter.GetBytes(Remap(ot.File, BitConverter.ToUInt32(inam.Data, i))));
                items.AddRange(BitConverter.GetBytes(armor));
                uint oid = self | ids.Get($"OTFT|{w.Name}|{(g.Outfit is { } og ? $"{og.Item1}|{og.Item2:X6}" : "none")}");
                records.Add(Wigs.Outfit(oid, $"{w.Name}Outfit{++k}", items.ToArray()));
                wigOutfits.Add((w, oid, g.Npcs));
            }
            wigCount++;
        }
        if (wigCount > 0) notes.Add($"{wigCount} wig(s) in {wigOutfits.Count} outfit(s) for NPCs whose faces were not patched; {Wigs.SpidName} hands them out (needs SPID)");

        var overridden = new List<string>();
        foreach (var (key, (rec, file)) in targets)
        {
            var subs = rec.Subs.Select(s => FormIdSubs.Contains(s.Type) && s.Data.Length == 4
                ? new Subrecord(s.Type, BitConverter.GetBytes(Remap(file, s.U32))) : s).ToList();
            // New extra parts go after the existing HNAMs (or after PNAM when there are none).
            int at = subs.FindLastIndex(s => s.Type == "HNAM");
            if (at < 0) at = subs.FindIndex(s => s.Type == "PNAM");
            at = at < 0 ? subs.Count : at + 1;
            var existing = subs.Where(s => s.Type == "HNAM").Select(s => s.U32).ToHashSet();
            // The hair's own sex picks the collider head parts: female ones on female hair, male ones on male hair, both on
            // unisex hair (a hair flagged neither way counts as female). Body colliders are one head part each, for their own sex.
            var data = rec.Subs.FirstOrDefault(s => s.Type == "DATA");
            byte sex = data is { Data.Length: > 0 } ? data.Data[0] : (byte)0;
            var mine = ExtrasFor(sex, wanted[HeadPartIndex.Norm(rec.Model!)]).Select(e => e.Male ? maleIds[e.Collider.MeshRel] : colliderIds[e.Collider.MeshRel]).Distinct();
            subs.InsertRange(at, mine.Where(id => !existing.Contains(id)).Select(id => new Subrecord("HNAM", BitConverter.GetBytes(id))));
            records.Add(new EspRecord
            {
                Type = "HDPT", FormId = Remap(file, rec.FormId), Flags = rec.Flags,
                VersionControl = 0, FormVersion = rec.FormVersion, VersionControl2 = 0, Subs = subs,
            });
            string origin = file.Owner(rec.FormId);
            overridden.Add($"{rec.EditorId} [{origin} {rec.FormId & 0xFFFFFF:X6}] from {file.Name}" +
                           (file.Name.Equals(origin, StringComparison.OrdinalIgnoreCase) ? "" : " (winning override)"));
        }

        string path = Path.Combine(outMod, PluginName);
        EspWriter.Write(path, masters, records, light: false, "smp-hair-tool",
            "SMP physics for converted hair: adds generated body/head colliders as extra head parts.");
        Wigs.WriteSpid(outMod, wigOutfits, PluginName);
        ids.Save(outMod);
        return new Result(path, overridden, notes);
    }

    /// <summary>
    /// The collider head parts a hair record with the given sex flags (DATA byte) gets, in order: female (or unknown) hair the female
    /// part, male hair the male part, unisex hair both; a female-only collider (the female body) always its single part, a male-only one (the male body) only on male or unisex hair.
    /// </summary>
    public static List<(ColliderBuilder.ColliderNif Collider, bool Male)> ExtrasFor(byte sex, IEnumerable<ColliderBuilder.ColliderNif> colliders)
    {
        bool male = (sex & Male) != 0, female = (sex & Female) != 0 || !male;
        var r = new List<(ColliderBuilder.ColliderNif, bool)>();
        foreach (var c in colliders)
        {
            if (c.FemaleOnly) { r.Add((c, false)); continue; }
            if (c.MaleOnly) { if (male) r.Add((c, false)); continue; }
            if (female) r.Add((c, false));
            if (male) r.Add((c, true));
        }
        return r;
    }

    /// <summary>
    /// Active plugins in load order (plugins.txt order; '*' marks active): the MO2 profile's plugins.txt, else the game's. Without
    /// either, every plugin by name, which is not a load order: callers that depend on order check <see cref="ModSource.PluginsTxt"/>.
    /// </summary>
    public static List<string> LoadOrder(ModSource src)
    {
        if (src.PluginsTxt is { } pt)
            return File.ReadAllLines(pt).Where(l => l.StartsWith('*')).Select(l => l[1..].Trim()).ToList();
        return PluginFiles(src).Keys.OrderBy(k => k).ToList();
    }

    /// <summary>
    /// A later run into the same output mod keeps the hairs an earlier run put in the plugin: every head part the existing
    /// SMP Hair Auto.esp overrides (by its model) comes back with the colliders it had, unless this run converts that hair
    /// again (the new batch wins). Without this, each run would drop the earlier hairs' colliders.
    /// </summary>
    private static void KeepEarlierHairs(string path, Dictionary<string, List<ColliderBuilder.ColliderNif>> wanted,
        List<ColliderBuilder.ColliderNif> known, List<string> notes)
    {
        if (!File.Exists(path)) return;
        EspFile old;
        try { old = EspFile.Read(path, "HDPT"); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException) { notes.Add($"could not read the existing {PluginName}: {ex.Message}"); return; }
        var byMesh = known.GroupBy(c => c.MeshRel, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        // Our own records (the colliders) are the ones the plugin itself owns.
        var colliderOf = old.Records.Where(r => old.Owner(r.FormId).Equals(old.Name, StringComparison.OrdinalIgnoreCase) && r.Model != null)
            .ToDictionary(r => r.FormId, r => r.Model!);
        int kept = 0;
        foreach (var r in old.Records.Where(r => !colliderOf.ContainsKey(r.FormId) && r.Model != null))
        {
            string model = HeadPartIndex.Norm(r.Model!);
            if (wanted.ContainsKey(model)) continue;
            var cols = r.Subs.Where(x => x.Type == "HNAM" && x.Data.Length == 4 && colliderOf.ContainsKey(x.U32))
                .Select(x => byMesh.GetValueOrDefault(colliderOf[x.U32])).ToList();
            if (cols.Count == 0) continue;
            if (cols.Any(c => c == null)) { notes.Add($"{r.EditorId}: an earlier collider is no longer available; kept without it"); }
            wanted[model] = cols.OfType<ColliderBuilder.ColliderNif>().DistinctBy(c => c.MeshRel).ToList();
            kept++;
        }
        if (kept > 0) notes.Add($"kept {kept} hair(s) from the earlier {PluginName}");
    }

    /// <summary>Plugin file name -> path, from the game's Data folder, the enabled mods and overwrite (highest priority wins).</summary>
    public static Dictionary<string, string> PluginFiles(ModSource src)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string dir)
        {
            foreach (var f in Directory.EnumerateFiles(dir))
                if (f.EndsWith(".esp", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".esm", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".esl", StringComparison.OrdinalIgnoreCase))
                    map[Path.GetFileName(f)] = f;
        }
        string? data = src.GameData != null && Directory.Exists(src.GameData) ? src.GameData : null;
        if (data != null) Add(data);
        foreach (var (dir, _) in src.Content()) Add(dir);
        if (data != null && src.DataWins) Add(data);
        return map;
    }
}

/// <summary>
/// The hairs converted into an output mod and the collider head parts each one gets (smp-hair-tool-hairs.json next to the
/// plugin), so the plugin can always be rebuilt for all of them, even after a run that crashed or was cancelled.
/// </summary>
internal static class HairManifest
{
    public const string FileName = "smp-hair-tool-hairs.json";

    public static SortedDictionary<string, List<string>> Load(string outMod)
    {
        string p = Path.Combine(outMod, FileName);
        var map = new SortedDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(p)) return map;
        try
        {
            var d = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(p));
            if (d != null) foreach (var (k, v) in d) map[k] = v;
        }
        catch (System.Text.Json.JsonException) { }
        return map;
    }

    public static void Save(string outMod, SortedDictionary<string, List<string>> hairs)
    {
        string p = Path.Combine(outMod, FileName);
        File.WriteAllText(p + ".partial", System.Text.Json.JsonSerializer.Serialize(hairs, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        File.Move(p + ".partial", p, overwrite: true);
    }
}

/// <summary>
/// The form IDs the plugin gave its own records (smp-hair-tool-ids.json next to the plugin): each record keeps its ID from build to build,
/// because a save remembers IDs (an outfit given to an NPC, a head part on a face). New records take the next free ID; an ID is never reused.
/// </summary>
internal sealed class IdMap
{
    public const string FileName = "smp-hair-tool-ids.json";
    private const uint First = 0x800;
    public uint Next { get; set; } = First;
    public Dictionary<string, uint> Ids { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static IdMap Load(string outMod)
    {
        string p = Path.Combine(outMod, FileName);
        try
        {
            if (File.Exists(p) && System.Text.Json.JsonSerializer.Deserialize<IdMap>(File.ReadAllText(p)) is { } m)
            {
                m.Ids = new Dictionary<string, uint>(m.Ids, StringComparer.OrdinalIgnoreCase);
                if (m.Ids.Count > 0) m.Next = Math.Max(m.Next, m.Ids.Values.Max() + 1);
                return m;
            }
        }
        catch (System.Text.Json.JsonException) { }
        return new IdMap();
    }

    /// <summary>The local form ID of the record with this key: its earlier ID, or a new one.</summary>
    public uint Get(string key)
    {
        if (!Ids.TryGetValue(key, out var id)) Ids[key] = id = Next++;
        return id;
    }

    public void Save(string outMod)
    {
        string p = Path.Combine(outMod, FileName);
        File.WriteAllText(p + ".partial", System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        File.Move(p + ".partial", p, overwrite: true);
    }
}
