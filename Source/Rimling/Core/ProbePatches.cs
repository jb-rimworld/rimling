#if RIMLING_PROBE
using HarmonyLib;

namespace Rimling.Core
{
    // TEST BUILDS ONLY (-p:RimlingProbe=true). A patch class whose target does not exist: Rimling must skip exactly this
    // class, list it in the start-up report and still apply every other patch class.
    [HarmonyPatch(typeof(Verse.Pawn), "RimlingProbe_NoSuchMethod")]
    static class ProbeFailingPatch
    {
        static void Postfix() { }
    }
}
#endif
