// L96 skin item runtime script. It sits on the skin item's prefab (the thing that is attached to the weapon's "mod_skin" slot).
//
// Attached to a weapon (the prefab has an ancestor named slotName): hides its own little chip mesh, finds the weapon's body renderers
// (stock / barrel / bolt / trigger, NOT anything below another mod_* slot) and gives them a copy of their own material with the
// albedo texture swapped for skinTexture. Normal map, shader and settings come from the weapon's own material, so nothing else is shipped.
// Detached / in the stash / in the icon renderer (no mod_skin ancestor): shows the chip, touches nothing.
// Destroyed or disabled: the weapon's original materials are put back.
//
// FIX (lag): when two L96SkinItem instances ended up on the same weapon_root (client log: two skin_l96_*(Clone) with identical parents, each
// doing "applied" = 4 renderers per frame, material names like gol_weapon_skin_skin_skin_... up to 700 suffixes), each one treated the OTHER
// one's skin material as the weapon's "original", copied it again and swapped it back every frame: ~2000 new Materials per weapon spawn.
// Now: (1) only ONE item owns a weapon_root at a time, (2) a skin material made by any item is recognised and traced back to the real
// original, so copies are never made from copies, (3) the renderer list is cached instead of GetComponentsInChildren every frame.
//
// FIX (box in the hands / preview): the game instantiates the mod prefab first and parents it into the weapon's mod_skin slot a moment later,
// so OnEnable saw no slot and the chip (a 7 cm box) stayed visible and the skin was never applied. Now the item re-checks when it is
// re-parented and keeps looking for the slot; the chip is hidden as soon as the item is anywhere inside a weapon (even before / without the
// slot) and is kept hidden every frame, because EFT turns renderers back on when it shows the weapon in the hands.
//
// FIX (skin can't be changed / NONE doesn't go back to the default skin): EFT's WeaponPrefab.ReturnToPool throws for the skin chip prefabs
// (no valid _weaponObject), so the OLD skin item was never deactivated / removed from mod_skin. It stayed attached and kept owning the weapon
// ("first one wins"), so a newly picked skin got owner=False and nothing changed, and with NONE the old skin was never restored.
// Now: (1) the plugin deactivates a skin item itself when the game returns it to the pool (L96SkinPlugin), (2) the NEWEST attached skin owns
// the weapon and makes the older one give the original materials back, (3) Restore only touches renderers that still carry OUR materials, so
// an old item that is disabled late can no longer wipe the new skin.
//
// IMPORTANT: this file is compiled TWICE with the same assembly name "L96Skins": by Unity (L96Skins.asmdef, so the bundle stores a script
// reference to assembly "L96Skins") and into the client plugin L96Skins.dll (Client/L96Skins.csproj, loaded by BepInEx). Keep it the same file.
using System.Collections.Generic;
using UnityEngine;

namespace L96Skins
{
    public class L96SkinItem : MonoBehaviour
    {
        public Texture2D skinTexture;
        public string slotName = "mod_skin";
        public string[] targetRenderers = new string[] { "stock", "barrel", "bolt", "bolt cover", "trigger" };
        // -1 = keep the weapon material's own smoothness; 0..1 = override (a glossy devil skin, say)
        public float smoothness = -1f;

        class Entry { public Renderer r; public Material[] original; }

        // set by L96SkinPlugin: L96SkinItem.LogHook = msg => Logger.LogInfo(msg);
        public static System.Action<string> LogHook;
        static void Log(string msg) { var h = LogHook; if (h != null) { try { h(msg); } catch { } } }
        int applied;
        static int stampCounter;   // attach order: the highest stamp is the skin the player picked last
        int stamp;

        // shared by ALL skin items: skin material -> the weapon's real original material
        static readonly Dictionary<Material, Material> skinToOriginal = new Dictionary<Material, Material>();
        // shared by ALL skin items: which item currently owns (skins) a given weapon_root
        static readonly Dictionary<Transform, L96SkinItem> owners = new Dictionary<Transform, L96SkinItem>();

        readonly List<Entry> entries = new List<Entry>();
        readonly Dictionary<Material, Material> made = new Dictionary<Material, Material>();
        readonly HashSet<Material> ours = new HashSet<Material>();
        readonly List<Renderer> targets = new List<Renderer>();
        Renderer[] own;
        Transform weaponRoot;
        bool attached;
        int frame;
        int idle;
        bool loggedDetached;
        string[] targetLower;

        void Awake() { own = GetComponentsInChildren<Renderer>(true); }

        void OnEnable() { frame = 0; Refresh(); }

        void OnDisable() { Restore(); Release(); }

        // the item itself was re-parented (pool -> weapon slot, or back)
        void OnTransformParentChanged() { if (isActiveAndEnabled) { frame = 0; Refresh(); } }

        // true if the item hangs somewhere inside a weapon (weapon_root or any mod_* slot above it), slot found or not
        bool InsideWeapon()
        {
            for (Transform t = transform.parent; t != null; t = t.parent)
                if (t.name == "weapon_root" || t.name.StartsWith("mod_")) return true;
            return false;
        }

        void SetChip(bool visible)
        {
            if (own == null) return;
            for (int i = 0; i < own.Length; i++)
                if (own[i] != null) { own[i].enabled = visible; own[i].forceRenderingOff = !visible; }
        }

        bool HasSlotAncestor()
        {
            for (Transform t = transform.parent; t != null; t = t.parent)
                if (t.name == slotName) return true;
            return false;
        }

        void OnDestroy()
        {
            Restore();
            Release();
            foreach (var m in made.Values) if (m != null) { skinToOriginal.Remove(m); Destroy(m); }
            made.Clear(); ours.Clear();
        }

        // the game may re-assign materials while it builds the weapon, so keep checking for a few seconds, then now and then
        void LateUpdate()
        {
            if (!attached)
            {
                // The game builds a held / previewed weapon by instantiating the mod prefab FIRST and parenting it into the weapon's
                // mod_skin slot a moment later (OnEnable ran with no slot above it -> chip stayed visible = a big box in the hands, skin
                // never applied). Keep looking for the slot: every frame for ~5 s, then twice a second.
                idle++;
                if ((idle < 300 || idle % 30 == 0) && HasSlotAncestor()) { Refresh(); return; }
                if (idle < 300 || idle % 30 == 0) SetChip(!InsideWeapon());
                return;
            }
            SetChip(false);   // EFT re-enables renderers when the weapon is drawn: keep the chip hidden
            frame++;
            if (frame < 240 || frame % 120 == 0) Apply();
            if (frame == 60 || frame == 600 || frame == 3600)
                Log("[L96SkinItem] " + name + " (frame " + frame + "): attached=" + attached + ", texture=" + (skinTexture != null ? skinTexture.name : "null") + ", applied=" + applied + ", owner=" + (weaponRoot != null && owners.ContainsKey(weaponRoot) && owners[weaponRoot] == this));
        }

        static string ChainOf(Transform t)
        {
            var sb = new System.Text.StringBuilder();
            int n = 0;
            for (; t != null && n < 8; t = t.parent, n++) { if (n > 0) sb.Append(" < "); sb.Append(t.name); }
            return sb.ToString();
        }

        void Release()
        {
            L96SkinItem o;
            if (weaponRoot != null && owners.TryGetValue(weaponRoot, out o) && o == this) owners.Remove(weaponRoot);
        }

        // true if this item may skin weapon_root (the first live attached item wins; a destroyed / disabled owner is replaced)
        bool Owns()
        {
            if (weaponRoot == null) return false;
            L96SkinItem o;
            if (owners.TryGetValue(weaponRoot, out o) && o != null && o != this && o.isActiveAndEnabled && o.attached)
            {
                if (o.stamp > stamp) return false;   // a newer skin is on this weapon
                o.Yield();                           // we are the newer one: the old skin hands the weapon back
            }
            owners[weaponRoot] = this;
            return true;
        }

        // a newer skin took over: put the weapon's own materials back so the new skin copies the real originals
        void Yield() { Restore(); targets.Clear(); }

        void Refresh()
        {
            Transform slot = null;
            for (Transform t = transform.parent; t != null; t = t.parent)
                if (t.name == slotName) { slot = t; break; }
            bool was = attached;
            attached = slot != null;
            idle = 0;
            if (attached && !was && loggedDetached) Log("[L96SkinItem] " + name + " now attached to " + slotName + " (parent chain: " + ChainOf(transform) + ")");

            SetChip(!(attached || InsideWeapon()));   // chip only shows in the stash / icon

            if (!attached)
            {
                Restore(); Release();
                if (!loggedDetached) { loggedDetached = true; Log("[L96SkinItem] " + name + " (enabled: not attached to a mod_skin slot yet, will keep looking)"); }
                return;
            }
            Transform oldRoot = weaponRoot;
            weaponRoot = null;
            for (Transform t = slot; t != null; t = t.parent)
                if (t.name.ToLowerInvariant() == "weapon_root") { weaponRoot = t; break; }
            if (weaponRoot == null)
            {
                weaponRoot = slot;
                while (weaponRoot.parent != null) weaponRoot = weaponRoot.parent;
            }
            if (!was || oldRoot != weaponRoot) stamp = ++stampCounter;
            if (oldRoot != weaponRoot)
            {
                L96SkinItem o;
                if (oldRoot != null && owners.TryGetValue(oldRoot, out o) && o == this) owners.Remove(oldRoot);
                targets.Clear();
            }
            Apply();
        }

        bool IsTarget(Renderer r)
        {
            if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) return false;
            if (r.transform.IsChildOf(transform)) return false;
            if (targetLower == null || targetLower.Length != targetRenderers.Length)
            {
                targetLower = new string[targetRenderers.Length];
                for (int i = 0; i < targetRenderers.Length; i++) targetLower[i] = targetRenderers[i].ToLowerInvariant();
            }
            string n = r.gameObject.name.ToLowerInvariant();
            bool named = false;
            for (int i = 0; i < targetLower.Length; i++)
                if (n == targetLower[i]) { named = true; break; }
            if (!named) return false;
            for (Transform t = r.transform.parent; t != null && t != weaponRoot; t = t.parent)
                if (t.name.StartsWith("mod_")) return false;      // a renderer that belongs to another attachment
            return true;
        }

        // the weapon's real material for m: if m is a skin material (ours or another item's) go back to what it was copied from
        static Material RealOriginal(Material m)
        {
            Material o;
            int guard = 0;
            while (m != null && skinToOriginal.TryGetValue(m, out o) && o != null && guard++ < 8) m = o;
            return m;
        }

        Material SkinOf(Material original)
        {
            if (original == null) return null;
            Material m;
            if (made.TryGetValue(original, out m) && m != null) return m;
            m = new Material(original);
            m.name = original.name + "_skin";
            m.mainTexture = skinTexture;
            if (smoothness >= 0f && m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smoothness);
            made[original] = m; ours.Add(m);
            skinToOriginal[m] = original;
            return m;
        }

        void RebuildTargets()
        {
            targets.Clear();
            var all = weaponRoot.GetComponentsInChildren<Renderer>(true);
            for (int k = 0; k < all.Length; k++)
                if (all[k] != null && IsTarget(all[k])) targets.Add(all[k]);
        }

        void Apply()
        {
            if (skinTexture == null || weaponRoot == null) return;
            if (!Owns()) return;
            if (targets.Count == 0 || frame % 120 == 0) RebuildTargets();

            for (int k = 0; k < targets.Count; k++)
            {
                var r = targets[k];
                if (r == null) continue;
                var cur = r.sharedMaterials;
                bool already = cur.Length > 0;
                for (int i = 0; i < cur.Length; i++) if (!ours.Contains(cur[i])) { already = false; break; }
                if (already) continue;

                Entry e = null;
                for (int i = 0; i < entries.Count; i++) if (entries[i].r == r) { e = entries[i]; break; }
                if (e == null) { e = new Entry(); e.r = r; entries.Add(e); }
                var orig = new Material[cur.Length];
                for (int i = 0; i < cur.Length; i++)
                    orig[i] = ours.Contains(cur[i]) ? (e.original != null && i < e.original.Length ? e.original[i] : RealOriginal(cur[i])) : RealOriginal(cur[i]);
                e.original = orig;

                var skinned = new Material[cur.Length];
                for (int i = 0; i < cur.Length; i++) skinned[i] = SkinOf(orig[i]);
                r.sharedMaterials = skinned;
                applied++;
            }
        }

        void Restore()
        {
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.r == null || e.original == null) continue;
                // only undo what WE did: if the renderer already carries another skin's (or the game's) materials leave it alone
                var cur = e.r.sharedMaterials;
                bool mine = cur.Length > 0;
                for (int j = 0; j < cur.Length; j++) if (!ours.Contains(cur[j])) { mine = false; break; }
                if (mine) e.r.sharedMaterials = e.original;
            }
            entries.Clear();
        }
    }
}
