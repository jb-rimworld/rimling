using System.Collections;
using System.Reflection;
using UnityEngine;
using Verse;

namespace Rimling.Tools.Cheats
{
    // Combat Extended compatibility via pure reflection — works WITH CE installed, and is inert
    // (no errors, no references) when CE is absent. Never hard-references the CE assembly.
    // Ported from Majestas (Source/Majestas/Tools/CECompat.cs), namespace only change.
    public static class CECompat
    {
        static int _state = -1; // -1 unknown, 0 absent, 1 active

        public static bool Active
        {
            get
            {
                if (_state < 0)
                {
                    bool a = false;
                    try { a = ModsConfig.IsActive("CETeam.CombatExtended") || GenTypes.GetTypeInAnyAssembly("CombatExtended.CompAmmoUser") != null; }
                    catch { a = false; }
                    _state = a ? 1 : 0;
                }
                return _state == 1;
            }
        }

        // For a ranged weapon, build a stack of matching ammo (magazine size × 10, FMJ preferred).
        // Returns null if CE is absent, the weapon needs no ammo, or anything cannot be resolved.
        public static Thing MakeAmmoFor(ThingDef weapon)
        {
            if (!Active || weapon == null || weapon.comps == null) return null;
            try
            {
                object props = null;
                foreach (var c in weapon.comps)
                    if (c != null && c.GetType().Name == "CompProperties_AmmoUser") { props = c; break; }
                if (props == null) return null;

                var pt = props.GetType();
                int mag = 0;
                var magF = pt.GetField("magazineSize");
                if (magF != null) { object mv = magF.GetValue(props); if (mv is int) mag = (int)mv; }

                var ammoSetF = pt.GetField("ammoSet");
                object ammoSet = ammoSetF != null ? ammoSetF.GetValue(props) : null;
                if (ammoSet == null) return null;

                var ammoTypesF = ammoSet.GetType().GetField("ammoTypes");
                var list = ammoTypesF != null ? ammoTypesF.GetValue(ammoSet) as IList : null;
                if (list == null || list.Count == 0) return null;

                const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                ThingDef ammoDef = null;
                foreach (var link in list)
                {
                    if (link == null) continue;
                    ThingDef ad = null;
                    var ammoField = link.GetType().GetField("ammo", BF);
                    if (ammoField != null) ad = ammoField.GetValue(link) as ThingDef;
                    if (ad == null) { var ammoProp = link.GetType().GetProperty("ammo", BF); if (ammoProp != null) ad = ammoProp.GetValue(link) as ThingDef; }
                    if (ad == null) continue;
                    if (ammoDef == null) ammoDef = ad;
                    string lbl = (ad.label ?? "").ToLowerInvariant();
                    if (lbl.Contains("fmj") || lbl.Contains("full metal")) { ammoDef = ad; break; }
                }
                if (ammoDef == null) return null;

                int count = Mathf.Max(1, (mag > 0 ? mag : 30) * 10);
                if (ammoDef.stackLimit > 0) count = Mathf.Min(count, ammoDef.stackLimit);
                var ammo = ThingMaker.MakeThing(ammoDef);
                ammo.stackCount = count;
                return ammo;
            }
            catch { return null; }
        }
    }
}
