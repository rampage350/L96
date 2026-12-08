using System.Reflection;
using System.Text.Json;

using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils.Cloners;
using SPTarkov.Common.Models.Logging;

namespace L96AWP;

// Adds the "mod_skin" slot to the L96 (config.json "weapons") and lets it take ONLY the skin items listed in config.json "skins".
// Same idea as the GOL mod's extraSlots "mod_skin" entry: a slot is cloned from one the weapon already has (mod_scope first) and renamed.
// The slot name must match the "mod_skin" node that Tarkov Tools > L96 Skins > 1 adds to the rig prefabs in Unity.
// Runs at PostLoad, after L96Mod (Preload) has created the skin items.
[Injectable(TypePriority = OnLoadOrder.PostLoad)]
public class L96SkinSlot(
    ISptLogger<L96SkinSlot> logger,
    TemplateTable templateTable,
    ICloner cloner) : IOnLoad
{
    private const string Tag = "[L96 skins] ";
    private const string SlotName = "mod_skin";

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try { Run(); }
        catch (Exception e) { logger.Error(Tag + "failed: " + e); }
        return Task.CompletedTask;
    }

    private void Run()
    {
        var dir = System.IO.Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        var cfgPath = System.IO.Path.Combine(dir, "config.json");
        if (!File.Exists(cfgPath)) { logger.Warning(Tag + "config.json not found, skipped"); return; }
        using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
        var skins = Read(doc.RootElement, "skins");
        var weapons = Read(doc.RootElement, "weapons");
        if (skins.Count == 0) { logger.Info(Tag + "no skins in config.json, nothing added"); return; }

        var ids = new List<MongoId>();
        foreach (var s in skins)
        {
            if (templateTable.Items.ContainsKey(new MongoId(s))) ids.Add(new MongoId(s));
            else logger.Warning(Tag + "skin item not found in the database (check db/CustomItems/skins_l96.json): " + s);
        }
        if (ids.Count == 0) return;

        foreach (var tpl in weapons)
        {
            if (!templateTable.Items.TryGetValue(new MongoId(tpl), out var gun) || gun?.Properties == null)
            { logger.Warning(Tag + "weapon " + tpl + " not found"); continue; }
            AddSlot(gun, tpl, ids);
            logger.Info(Tag + "weapon " + tpl + " slots now: " + string.Join(", ", (gun.Properties.Slots ?? Enumerable.Empty<Slot>()).Select(s => s.Name)));
        }
    }

    private static List<string> Read(JsonElement root, string name)
    {
        var list = new List<string>();
        if (root.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var e in arr.EnumerateArray()) { var s = e.GetString(); if (!string.IsNullOrEmpty(s)) list.Add(s); }
        return list;
    }

    private void AddSlot(TemplateItem gun, string gunTpl, List<MongoId> ids)
    {
        var p = gun.Properties!;
        var list = (p.Slots ?? Enumerable.Empty<Slot>()).ToList();
        var existing = list.FirstOrDefault(s => s.Name == SlotName);
        if (existing != null)
        {
            var ef = existing.Properties?.Filters?.ToList();
            if (ef == null || ef.Count == 0) { logger.Warning(Tag + SlotName + " exists on " + gunTpl + " but has no filter object, not changed"); return; }
            for (var i = 0; i < ef.Count; i++)
            {
                if (ef[i].Filter == null) continue;
                ef[i].Filter!.Clear();
                if (i == 0) foreach (var id in ids) ef[i].Filter!.Add(id);
            }
            logger.Info(Tag + SlotName + " already existed on " + gunTpl + ": allowed list replaced (" + ids.Count + " skin(s))");
            return;
        }

        var template = list.FirstOrDefault(s => s.Name == "mod_scope") ?? list.FirstOrDefault(s => s.Name == "mod_mount") ?? list.FirstOrDefault();
        if (template == null) { logger.Warning(Tag + "weapon " + gunTpl + " has no slot to clone"); return; }
        var slot = cloner.Clone(template)!;
        slot.GetType().GetProperty("Name")?.GetSetMethod(true)?.Invoke(slot, new object[] { SlotName });
        slot.Id = new MongoId();
        slot.Parent = new MongoId(gunTpl);
        var req = slot.GetType().GetProperty("Required");
        if (req != null && req.CanWrite && (Nullable.GetUnderlyingType(req.PropertyType) ?? req.PropertyType) == typeof(bool)) req.SetValue(slot, false);

        var filters = slot.Properties?.Filters?.ToList();
        if (filters == null || filters.Count == 0) { logger.Warning(Tag + "slot template has no filter object, " + SlotName + " not added"); return; }
        for (var i = 0; i < filters.Count; i++)
        {
            if (filters[i].Filter == null) continue;
            filters[i].Filter!.Clear();
            if (i == 0) foreach (var id in ids) filters[i].Filter!.Add(id);
        }
        list.Add(slot);
        p.Slots = list;
        logger.Info(Tag + "added " + SlotName + " to " + gunTpl + " (" + ids.Count + " skin(s))");
    }
}
