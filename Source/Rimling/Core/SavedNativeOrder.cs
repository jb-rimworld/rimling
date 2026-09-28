using Verse;
using Verse.AI;

namespace Rimling.Core
{
    // Public command, stable native identity and observed outcome, never a serialized duplicate Job.
    // Pawn/target references are resolved by the game's own cross-reference loading pass.
    public sealed class SavedNativeOrder : IExposable
    {
        public int Id, Tick, UpdatedTick, PawnId = -1, TargetId = -1, MapId = -1, JobLoadId = -1;
        public Pawn Pawn;
        public Thing Target;
        public string JobDef, Action, Status = "accepted", Reason;
        public bool DraftedForTend, WithAmmo;
        public int AmmoCount, FollowUpOrderId;
        public string FollowUpState;
        internal Job LiveJob;
        internal int Generation;
        public void ExposeData()
        {
            Action = XmlSafe.Clean(Action); Reason = XmlSafe.Clean(Reason); FollowUpState = XmlSafe.Clean(FollowUpState);
            Scribe_Values.Look(ref Id, "id");
            Scribe_Values.Look(ref Tick, "issuedTick");
            Scribe_Values.Look(ref UpdatedTick, "updatedTick");
            Scribe_Values.Look(ref PawnId, "pawnId", -1);
            Scribe_Values.Look(ref TargetId, "targetId", -1);
            Scribe_Values.Look(ref MapId, "mapId", -1);
            Scribe_Values.Look(ref JobLoadId, "jobLoadId", -1);
            Scribe_References.Look(ref Pawn, "pawn");
            Scribe_References.Look(ref Target, "target");
            Scribe_Values.Look(ref JobDef, "jobDef");
            Scribe_Values.Look(ref Action, "action");
            Scribe_Values.Look(ref Status, "status", "unknown");
            Scribe_Values.Look(ref Reason, "reason");
            Scribe_Values.Look(ref DraftedForTend, "draftedForTend");
            Scribe_Values.Look(ref WithAmmo, "withAmmo");
            Scribe_Values.Look(ref AmmoCount, "ammoCount");
            Scribe_Values.Look(ref FollowUpOrderId, "followUpOrderId");
            Scribe_Values.Look(ref FollowUpState, "followUpState");
            Action = XmlSafe.Clean(Action); Reason = XmlSafe.Clean(Reason); FollowUpState = XmlSafe.Clean(FollowUpState);
        }
    }
}
