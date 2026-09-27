using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using RimWorld;
using Verse;
using Verse.AI;

namespace Rimling.Core.Compat
{
    // Capability-probed CE gameplay adapter. Never references CE types at compile time, never writes ammo counts.
    public static class CombatExtendedAdapter
    {
        static object Get(object obj, string name)
        {
            if (obj == null) return null;
            var t = obj.GetType();
            return t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj)
                ?? t.GetField(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj);
        }
        static object Comp(ThingWithComps t, string name) => t?.AllComps?.FirstOrDefault(c => IsComp(c.GetType(), "CombatExtended." + name));
        static bool IsComp(Type type, string name) { for (var t = type; t != null; t = t.BaseType) if (t.FullName == name) return true; return false; }
        static object Ammo(Pawn p) => Comp(p.equipment?.Primary, "CompAmmoUser");
        static bool Bool(object o, string key, bool fallback = false) => Get(o, key) is bool b ? b : fallback;
        public static JsonValue State(Pawn p)
        {
            try
            {
                var ammo = Ammo(p); var inv = Comp(p, "CompInventory");
                if (ammo == null && inv == null) return null;
                var o = JsonValue.NewObject().Set("supported", true);
                if (ammo != null)
                {
                    o.Set("uses_ammo", Bool(ammo, "UseAmmo")).Set("ready", Bool(ammo, "CanBeFiredNow"))
                        .Set("magazine", Convert.ToInt32(Get(ammo, "CurMagCount") ?? 0)).Set("magazine_size", Convert.ToInt32(Get(ammo, "MagSize") ?? 0));
                    if (Get(ammo, "CurAmmoSet") is Def set) o.Set("ammo_set", set.defName);
                    if (Get(ammo, "CurrentAmmo") is Def current) o.Set("loaded_ammo", current.defName);
                    var defs = Compatible(ammo);
                    o["compatible_ammo"] = JsonValue.ArrayOf(defs.Select(d => d.defName));
                    o.Set("reserve", p.inventory?.innerContainer.Where(t => defs.Contains(t.def)).Sum(t => t.stackCount) ?? 0);
                }
                if (inv != null)
                    foreach (var key in new[] { "currentWeight", "capacityWeight", "currentBulk", "capacityBulk" })
                        if (Get(inv, key) is float f) o.Set(key, Math.Round(f, 1));
                var suppression = Comp(p, "CompSuppressable");
                if (suppression != null) o.Set("suppressed", Bool(suppression, "isSuppressed"));
                o.Set("reloading", p.CurJobDef?.defName == "ReloadWeapon");
                return o;
            }
            catch { return JsonValue.NewObject().Set("supported", false).Set("reason", "CE API changed; readiness unknown."); }
        }
        static ThingDef[] Compatible(object ammo)
        {
            var links = Get(Get(ammo, "CurAmmoSet"), "ammoTypes") as IEnumerable;
            return links == null ? new ThingDef[0] : links.Cast<object>().Select(x => Get(x, "ammo") as ThingDef).Where(x => x != null).ToArray();
        }
        public static bool IsCompatibleAmmo(Pawn p, ThingDef def)
        { try { return Compatible(Ammo(p)).Contains(def); } catch { return false; } }
        public static bool Ready(Pawn p)
        {
            try { var ammo = Ammo(p); return ammo == null || Bool(ammo, "CanBeFiredNow"); }
            catch { return false; }
        }
        public static bool CanCarry(Pawn p, Thing item, int count)
        {
            try
            {
                var inv = Comp(p, "CompInventory");
                var m = inv?.GetType().GetMethod("CanFitInInventory", new[] { typeof(Thing), typeof(int).MakeByRefType(), typeof(bool), typeof(bool) });
                object[] args = { item, 0, false, false };
                return m != null && (bool)m.Invoke(inv, args) && (int)args[1] >= count;
            }
            catch { return false; }
        }
        public static Job ReloadJob(Pawn p, out string error)
        {
            error = "No compatible CE reload capability or carried ammunition. Equip a weapon, take matching ammo, then reload.";
            try
            {
                var ammo = Ammo(p);
                if (ammo == null || !Bool(ammo, "HasMagazine")) return null;
                if (Bool(ammo, "FullMagazine")) { error = "Magazine is full."; return null; }
                if (Bool(ammo, "UseAmmo") && !Bool(ammo, "HasAmmo")) return null;
                // The same native job factory used by CE's reload command; time and ammo consumption stay in its job driver.
                return ammo.GetType().GetMethod("TryMakeReloadJob", Type.EmptyTypes)?.Invoke(ammo, null) as Job;
            }
            catch { error = "CE reload API unavailable; no ammunition was changed."; return null; }
        }
    }
}
