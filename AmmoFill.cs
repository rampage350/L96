using System.Reflection;
using System.Text.Json;

using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Common.Models.Logging;

namespace L96AWP;

// Runs after every other mod has loaded its items, so modded 7.62x51 ammo is included too.
// Every ammo item whose Caliber equals config.json "ammoCaliber" (default Caliber762x51), plus anything in "ammoTpls",
// is allowed in the L96 chamber and in both L96 magazines. Only templates are edited, no items are added.
[Injectable(TypePriority = OnLoadOrder.PostLoad)]
public class L96AmmoFill(ISptLogger<L96AmmoFill> logger, TemplateTable templateTable) : IOnLoad
{
    private const string Tag = "[L96 ammo] ";
    private static readonly MongoId AmmoRoot = new("5485a8684bdc2da71d8b4567");

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try { Run(); }
        catch (Exception e) { logger.Error(Tag + "failed: " + e); }
        return Task.CompletedTask;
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

    private void Run()
    {
        var dir = System.IO.Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        using var doc = JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(dir, "config.json")));
        var root = doc.RootElement;
        var caliber = root.TryGetProperty("ammoCaliber", out var c) ? c.GetString() ?? "Caliber762x51" : "Caliber762x51";
        List<string> Read(string name)
        {
            var l = new List<string>();
            if (root.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array)
                foreach (var e in a.EnumerateArray()) { var s = e.GetString(); if (!string.IsNullOrEmpty(s)) l.Add(s); }
            return l;
        }
        var weapons = Read("weapons"); var mags = Read("magazines");

        var ammo = new HashSet<MongoId>();
        foreach (var kv in templateTable.Items)
        {
            var it = kv.Value;
            if (it?.Properties == null || !IsUnder(it, AmmoRoot)) continue;
            var cal = it.Properties.GetType().GetProperty("Caliber")?.GetValue(it.Properties)?.ToString();
            if (string.Equals(cal, caliber, StringComparison.OrdinalIgnoreCase)) ammo.Add(kv.Key);
        }
        foreach (var a in Read("ammoTpls"))
            if (templateTable.Items.ContainsKey(new MongoId(a))) ammo.Add(new MongoId(a));
        logger.Info(Tag + ammo.Count + " ammo type(s) of " + caliber);
        if (ammo.Count == 0) { logger.Warning(Tag + "no ammo found for " + caliber + ", chamber and magazines left as they are"); return; }

        void Fill(IEnumerable<Slot>? slots)
        {
            if (slots == null) return;
            foreach (var s in slots)
            {
                var filters = s.Properties?.Filters;
                if (filters == null) continue;
                foreach (var f in filters)
                {
                    if (f.Filter == null) continue;
                    f.Filter.Clear();
                    foreach (var id in ammo) f.Filter.Add(id);
                }
            }
        }
        foreach (var w in weapons)
            if (templateTable.Items.TryGetValue(new MongoId(w), out var gun) && gun?.Properties != null) Fill(gun.Properties.Chambers);
        foreach (var m in mags)
            if (templateTable.Items.TryGetValue(new MongoId(m), out var mag) && mag?.Properties != null) Fill(mag.Properties.Cartridges);
        logger.Info(Tag + "chamber and magazines accept all " + caliber + " ammo");
    }
}
