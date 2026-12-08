using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils.Cloners;
using SPTarkov.Common.Models.Logging;

namespace L96AWP;

// Attachment slots of the L96 (config.json "attachments"). Runs at PostLoad so modded items are in the database too.
//   mod_sight_front  -> ONLY the L96 front sight (custom item, prefab mod_mount_000)
//   mod_mount_001    -> ONLY the L96 bipod mount (custom item, prefab attachment_l96); that mount's own slot "mod_bipod" takes every bipod
//   mod_mount_002    -> ONLY the Magpul M-LOK 4.1" rail; that rail is changed to accept only hand grips (foregrips)
//   mod_mount_003/4  -> laser rails 2" to 3" (mounts that have a mod_tactical slot), one on each side of the fore-end
//   scope_l96        -> custom scope (clone of the EOTech Vudu 1-6x24): allowed on the weapon's mod_scope slot and on every mount slot that takes the Vudu
// Items are found by their English name where no id is given, so the log lists every match: check it.
[Injectable(TypePriority = OnLoadOrder.PostLoad)]
public class L96Attachments(
    ISptLogger<L96Attachments> logger,
    TemplateTable templateTable,
    LocaleTable localeTable,
    ICloner cloner) : IOnLoad
{
    private const string Tag = "[L96 attach] ";
    private static readonly MongoId BipodRoot   = new("55818afb4bdc2dde698b456d");
    private static readonly MongoId ForegripRoot = new("55818af64bdc2d5b648b4570");
    private static readonly MongoId MountRoot   = new("55818b224bdc2dde698b456f");

    private sealed class Cfg
    {
        public bool enabled { get; set; } = true;
        public string frontSightTpl { get; set; } = "";
        public string bipodMountTpl { get; set; } = "";
        public string frontSightSlot { get; set; } = "mod_sight_front";
        public string bipodMountSlot { get; set; } = "mod_mount_001";
        public string railSlot { get; set; } = "mod_mount_002";
        public List<string> sideSlots { get; set; } = new() { "mod_mount_003", "mod_mount_004" };
        public List<string> railNameContains { get; set; } = new() { "magpul", "m-lok", "4.1" };
        public List<string> railTpls { get; set; } = new();
        public List<string> sideMountTpls { get; set; } = new();
        // side rails (mod_mount_003/4) whose English name contains any of these are left out (case-insensitive), e.g. "quad rail"
        public List<string> sideExcludeNameContains { get; set; } = new() { "quad rail" };
        // ...and side rails with these ids are left out too
        public List<string> sideExcludeTpls { get; set; } = new();
        public double sideMinInches { get; set; } = 2.0;
        public double sideMaxInches { get; set; } = 3.0;
        public List<string> bipodExcludeTpls { get; set; } = new();
        // only these bipods fit the bipod mount: Harris 1A2-BRM (picatinny) + Atlas BT10 V8. Empty = every bipod
        public List<string> bipodTpls { get; set; } = new() { "5888961624597754281f93f3", "6644920d49817dc7d505ca71" };
        public string scopeTpl { get; set; } = "";
        public string scopeCloneTpl { get; set; } = "5b3b99475acfc432ff4dcbee";   // EOTech Vudu 1-6x24 30mm
        public string scopeSlot { get; set; } = "mod_mount";
    }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try { Run(); }
        catch (Exception e) { logger.Error(Tag + "failed: " + e); }
        return Task.CompletedTask;
    }

    private bool Get(string tpl, out TemplateItem item)
    {
        if (!string.IsNullOrEmpty(tpl) && templateTable.Items.TryGetValue(new MongoId(tpl), out var f) && f != null) { item = f; return true; }
        item = null!;
        return false;
    }

    private bool IsUnder(TemplateItem it, MongoId root)
    {
        var cur = it.Parent;
        for (var i = 0; i < 12; i++)
        {
            if (cur.Equals(root)) return true;
            if (!templateTable.Items.TryGetValue(cur, out var n) || n == null) return false;
            cur = n.Parent;
        }
        return false;
    }

    // id -> English item name, read from the locale table by reflection (a changed API only logs a warning)
    private Dictionary<string, string> LoadNames()
    {
        var names = new Dictionary<string, string>();
        try
        {
            var global = localeTable.GetType().GetProperty("Global")?.GetValue(localeTable) as System.Collections.IDictionary;
            if (global == null) { logger.Warning(Tag + "LocaleTable.Global not reachable, items can only be found by id"); return names; }
            object? lazy = null;
            foreach (System.Collections.DictionaryEntry de in global)
            {
                if (lazy == null) lazy = de.Value;
                if (string.Equals(de.Key?.ToString(), "en", StringComparison.OrdinalIgnoreCase)) { lazy = de.Value; break; }
            }
            var value = lazy?.GetType().GetProperty("Value")?.GetValue(lazy);
            if (value is IDictionary<string, string> d)
                foreach (var kv in d)
                    if (kv.Key.EndsWith(" Name")) names[kv.Key.Substring(0, kv.Key.Length - 5)] = kv.Value;
            if (names.Count == 0) logger.Warning(Tag + "no English item names found, items can only be found by id");
        }
        catch (Exception e) { logger.Warning(Tag + "could not read item names: " + e.Message); }
        return names;
    }

    private static double? Inches(string name)
    {
        var m = Regex.Match(name, "(\\d+(?:[.,]\\d+)?)\\s*(?:\"|\u201D|\u2033|in\\b|inch)", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return double.TryParse(m.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static void FillSlot(Slot slot, IEnumerable<MongoId> ids)
    {
        var filters = slot.Properties?.Filters?.ToList();
        if (filters == null || filters.Count == 0) return;
        for (var i = 0; i < filters.Count; i++)
        {
            if (filters[i].Filter == null) continue;
            filters[i].Filter!.Clear();
            if (i == 0) foreach (var id in ids) filters[i].Filter!.Add(id);
        }
    }

    private Slot? NewSlot(Slot template, string name, string parentTpl, IEnumerable<MongoId> ids)
    {
        var slot = cloner.Clone(template);
        if (slot == null) return null;
        slot.GetType().GetProperty("Name")?.GetSetMethod(true)?.Invoke(slot, new object[] { name });
        slot.Id = new MongoId();
        slot.Parent = new MongoId(parentTpl);
        FillSlot(slot, ids);
        return slot;
    }

    private void SetWeaponSlot(TemplateItem gun, string gunTpl, string slotName, List<MongoId> ids)
    {
        var p = gun.Properties!;
        var list = (p.Slots ?? Enumerable.Empty<Slot>()).ToList();
        var slot = list.FirstOrDefault(s => s.Name == slotName);
        if (slot != null) { FillSlot(slot, ids); }
        else
        {
            var template = list.FirstOrDefault(s => s.Name == "mod_mount") ?? list.FirstOrDefault();
            if (template == null) { logger.Warning(Tag + "weapon " + gunTpl + " has no slot to clone for " + slotName); return; }
            var made = NewSlot(template, slotName, gunTpl, ids);
            if (made == null) return;
            list.Add(made);
        }
        p.Slots = list;
        logger.Info(Tag + "weapon " + gunTpl + ": " + slotName + " accepts " + ids.Count + " item(s)");
    }

    private static void SetParent(TemplateItem it, MongoId parent)
    {
        it.GetType().GetProperty("Parent")?.GetSetMethod(true)?.Invoke(it, new object[] { parent });
    }

    // Logs the parent category of a custom attachment and corrects it. A custom item that ends up under the wrong category is
    // given the wrong resource type by the client (it tries to build it as a weapon: "Invalid _weaponObject" in the client log).
    private void CheckParent(string label, string tpl, MongoId expected)
    {
        if (!Get(tpl, out var it)) return;
        var before = it.Parent;
        logger.Info(Tag + label + " " + tpl + ": parent " + before + " (expected " + expected + ")");
        if (!before.Equals(expected))
        {
            SetParent(it, expected);
            logger.Warning(Tag + label + " " + tpl + ": parent was wrong, set to " + expected);
        }
    }

    private void AddToSlot(TemplateItem gun, string gunTpl, string slotName, MongoId id)
    {
        var p = gun.Properties!;
        var list = (p.Slots ?? Enumerable.Empty<Slot>()).ToList();
        var slot = list.FirstOrDefault(s => s.Name == slotName);
        // never create a separate slot for the scope: it goes into the weapon's existing slot only
        if (slot == null) { logger.Warning(Tag + "weapon " + gunTpl + ": slot " + slotName + " not found, scope not added there"); return; }
        var filters = slot.Properties?.Filters?.ToList();
        if (filters == null || filters.Count == 0 || filters[0].Filter == null) { logger.Warning(Tag + "weapon " + gunTpl + ": slot " + slotName + " has no filter to extend"); return; }
        filters[0].Filter!.Add(id);
        logger.Info(Tag + "weapon " + gunTpl + ": " + slotName + " now also accepts the L96 scope (existing slot)");
    }

    private void Run()
    {
        var dir = System.IO.Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        using var doc = JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(dir, "config.json")));
        var opt = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var cfg = doc.RootElement.TryGetProperty("attachments", out var a) ? JsonSerializer.Deserialize<Cfg>(a.GetRawText(), opt) ?? new Cfg() : new Cfg();
        if (!cfg.enabled) { logger.Info(Tag + "disabled in config.json"); return; }

        var weapons = new List<string>();
        if (doc.RootElement.TryGetProperty("weapons", out var w))
            foreach (var e in w.EnumerateArray()) { var s = e.GetString(); if (!string.IsNullOrEmpty(s)) weapons.Add(s); }
        if (weapons.Count == 0) { logger.Warning(Tag + "no weapons in config.json"); return; }

        var names = LoadNames();
        string NameOf(MongoId id) => names.TryGetValue(id.ToString(), out var n) ? n : id.ToString();

        // category nodes (some item uses them as parent) are not real items
        var nodes = new HashSet<MongoId>();
        foreach (var kv in templateTable.Items) if (kv.Value != null) nodes.Add(kv.Value.Parent);

        // slot template: the weapon's own mod_mount slot
        Slot? slotTemplate = null;
        foreach (var wt in weapons)
            if (Get(wt, out var g0) && g0.Properties?.Slots != null)
            { slotTemplate = g0.Properties.Slots.FirstOrDefault(s => s.Name == "mod_mount") ?? g0.Properties.Slots.FirstOrDefault(); if (slotTemplate != null) break; }
        if (slotTemplate == null) { logger.Warning(Tag + "no slot to use as a template, nothing done"); return; }

        // ---------------- front sight item: no slots of its own
        var frontOk = Get(cfg.frontSightTpl, out var front);
        if (frontOk) { front.Properties!.Slots = new List<Slot>(); logger.Info(Tag + "front sight item " + cfg.frontSightTpl + " ready"); }
        else logger.Warning(Tag + "front sight item not found: " + cfg.frontSightTpl);

        // ---------------- bipod mount item: one slot "mod_bipod" taking every bipod
        var bipods = new List<MongoId>();
        if (cfg.bipodTpls.Count > 0)
        {
            foreach (var b in cfg.bipodTpls)
                if (Get(b, out _)) bipods.Add(new MongoId(b)); else logger.Warning(Tag + "bipodTpls id not found: " + b);
            logger.Info(Tag + "bipod mount accepts only: " + string.Join(", ", bipods.Select(NameOf)));
        }
        else
        {
            var exclude = cfg.bipodExcludeTpls.Select(x => new MongoId(x)).ToHashSet();
            foreach (var kv in templateTable.Items)
                if (kv.Value != null && !nodes.Contains(kv.Key) && IsUnder(kv.Value, BipodRoot) && !exclude.Contains(kv.Key)) bipods.Add(kv.Key);
            logger.Info(Tag + bipods.Count + " bipod(s) allowed on the bipod mount");
        }
        var mountOk = Get(cfg.bipodMountTpl, out var mount);
        if (mountOk)
        {
            var bs = NewSlot(slotTemplate, "mod_bipod", cfg.bipodMountTpl, bipods);
            mount.Properties!.Slots = bs != null ? new List<Slot> { bs } : new List<Slot>();
        }
        else logger.Warning(Tag + "bipod mount item not found: " + cfg.bipodMountTpl);

        // ---------------- Magpul M-LOK 4.1" rail: only hand grips
        var rails = new HashSet<MongoId>();
        foreach (var r in cfg.railTpls) if (Get(r, out _)) rails.Add(new MongoId(r)); else logger.Warning(Tag + "railTpls id not found: " + r);
        if (rails.Count == 0 && cfg.railNameContains.Count > 0)
            foreach (var kv in templateTable.Items)
            {
                if (kv.Value == null || nodes.Contains(kv.Key) || !names.TryGetValue(kv.Key.ToString(), out var n)) continue;
                if (cfg.railNameContains.All(t => n.Contains(t, StringComparison.OrdinalIgnoreCase))) rails.Add(kv.Key);
            }
        logger.Info(Tag + "M-LOK 4.1\" rail match: " + (rails.Count == 0 ? "NONE (set attachments.railTpls)" : string.Join(", ", rails.Select(r => NameOf(r) + " [" + r + "]"))));
        var foregrips = new List<MongoId>();
        foreach (var kv in templateTable.Items)
            if (kv.Value != null && !nodes.Contains(kv.Key) && IsUnder(kv.Value, ForegripRoot)) foregrips.Add(kv.Key);
        foreach (var r in rails)
        {
            if (!Get(r.ToString(), out var rail) || rail.Properties == null) continue;
            var keep = (rail.Properties.Slots ?? Enumerable.Empty<Slot>()).Where(s => s.Name != null && s.Name.Contains("foregrip")).ToList();
            foreach (var s in keep) FillSlot(s, foregrips);
            if (keep.Count == 0)
            {
                var ns = NewSlot(slotTemplate, "mod_foregrip", r.ToString(), foregrips);
                if (ns != null) keep.Add(ns);
            }
            rail.Properties.Slots = keep;
            logger.Info(Tag + "rail " + NameOf(r) + ": now only a hand grip slot (" + foregrips.Count + " grips)");
        }

        // ---------------- laser rails 2" .. 3"
        var side = new HashSet<MongoId>();
        foreach (var s in cfg.sideMountTpls) if (Get(s, out _)) side.Add(new MongoId(s)); else logger.Warning(Tag + "sideMountTpls id not found: " + s);
        foreach (var kv in templateTable.Items)
        {
            var it = kv.Value;
            if (it?.Properties == null || nodes.Contains(kv.Key) || !IsUnder(it, MountRoot)) continue;
            if (!(it.Properties.Slots ?? Enumerable.Empty<Slot>()).Any(s => s.Name != null && s.Name.StartsWith("mod_tactical"))) continue;
            if (!names.TryGetValue(kv.Key.ToString(), out var n)) continue;
            var inch = Inches(n);
            if (inch.HasValue && inch.Value >= cfg.sideMinInches && inch.Value <= cfg.sideMaxInches) side.Add(kv.Key);
        }
        // quad rails (and anything else listed in config.json) do not go on the side slots
        var sideExcludeIds = cfg.sideExcludeTpls.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => new MongoId(x)).ToHashSet();
        var sideDropped = side
            .Where(id => sideExcludeIds.Contains(id)
                || (names.TryGetValue(id.ToString(), out var sn0)
                    && cfg.sideExcludeNameContains.Any(t => !string.IsNullOrWhiteSpace(t) && sn0.Contains(t, StringComparison.OrdinalIgnoreCase))))
            .ToList();
        foreach (var id in sideDropped) side.Remove(id);
        if (sideDropped.Count > 0) logger.Info(Tag + "side rails: excluded " + sideDropped.Count + " item(s): " + string.Join(", ", sideDropped.Select(NameOf).OrderBy(x => x)));
        logger.Info(Tag + side.Count + " laser rail(s) 2\"-3\": " + string.Join(", ", side.Select(NameOf).OrderBy(x => x)));

        // ---------------- scope: allowed wherever the Vudu 1-6x24 is allowed (mounts, rings), plus the weapon's own scope slot
        var scopeOk = Get(cfg.scopeTpl, out var scopeItem);
        if (scopeOk)
        {
            var scopeId = new MongoId(cfg.scopeTpl);
            if (Get(cfg.scopeCloneTpl, out var vudu))
            {
                logger.Info(Tag + "scope: cloned from " + NameOf(new MongoId(cfg.scopeCloneTpl)));
                CheckParent("scope", cfg.scopeTpl, vudu.Parent);
            }
            else logger.Warning(Tag + "scope: Vudu template not found: " + cfg.scopeCloneTpl + " (scope will not fit any mount)");
            var vuduId = new MongoId(cfg.scopeCloneTpl);
            var added = 0;
            foreach (var kv in templateTable.Items)
            {
                var slots = kv.Value?.Properties?.Slots;
                if (slots == null || kv.Key.Equals(scopeId)) continue;
                foreach (var sl in slots)
                {
                    var fl = sl.Properties?.Filters;
                    if (fl == null) continue;
                    foreach (var f in fl)
                        if (f.Filter != null && f.Filter.Contains(vuduId)) { f.Filter.Add(scopeId); added++; }
                }
            }
            logger.Info(Tag + "scope " + cfg.scopeTpl + " added to " + added + " slot filter(s) that take the Vudu");
        }
        else if (!string.IsNullOrEmpty(cfg.scopeTpl)) logger.Warning(Tag + "scope item not found: " + cfg.scopeTpl);

        // the two custom attachments must sit under the Mount category, or the client builds them as weapons
        if (frontOk) CheckParent("front sight", cfg.frontSightTpl, MountRoot);
        if (mountOk) CheckParent("bipod mount", cfg.bipodMountTpl, MountRoot);

        // ---------------- weapon slots
        foreach (var wt in weapons)
        {
            if (!Get(wt, out var gun) || gun.Properties == null) { logger.Warning(Tag + "weapon " + wt + " not found"); continue; }
            if (frontOk) SetWeaponSlot(gun, wt, cfg.frontSightSlot, new List<MongoId> { new MongoId(cfg.frontSightTpl) });
            if (mountOk) SetWeaponSlot(gun, wt, cfg.bipodMountSlot, new List<MongoId> { new MongoId(cfg.bipodMountTpl) });
            if (rails.Count > 0) SetWeaponSlot(gun, wt, cfg.railSlot, rails.ToList());
            if (side.Count > 0) foreach (var sn in cfg.sideSlots) SetWeaponSlot(gun, wt, sn, side.ToList());
            if (scopeOk) AddToSlot(gun, wt, cfg.scopeSlot, new MongoId(cfg.scopeTpl));
        }
    }
}
