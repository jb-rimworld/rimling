using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Brain
{
    // One kind of unrequested moment (random-mode wake): what the model is asked to do, and what it may change.
    internal sealed class WakeFlavor
    {
        public string Id;
        public string Text;                        // English instruction for the model (body of the [RANDOM] prompt)
        public ToolPolicy Policy = ToolPolicy.ReadsOnly;
        public string[] Tools;                     // ReadsPlusListed: the only tools that may change anything
        public float Weight = 1f;

        public bool Acts => Policy == ToolPolicy.ReadsPlusListed || Policy == ToolPolicy.ReadsPlusPact;
        public bool Prank => Tools != null && Array.IndexOf(Tools, AgentTurn.PrankTool) >= 0;

        public WakeFlavor With(float weight) => new WakeFlavor { Id = Id, Text = Text, Policy = Policy, Tools = Tools, Weight = weight };
    }

    // Personality presets (settings.personality, RimlingSettings.PersonalityIds) with real effects:
    //  - a persona text in the system prompt (tone, attitude),
    //  - a tone hint for observation (curious) wakes,
    //  - weighted random-mode flavors: good gives small gifts and warnings, evil taunts, plays mean (visible, harmless)
    //    pranks and offers harsh pacts, chaotic causes harmless random events, caring looks after mood and health,
    //    sneaky whispers hints and - with allowSneakyActions - plays SECRET pranks (secret_prank: the change stays
    //    hidden in the action list until Rimling confesses 1-3 in-game days later). Sarcastic and royal change the tone.
    // Every unrequested action is capped at the Cheat tier (never Destructive) and at one change per moment.
    // MAIN THREAD (reads the tool registry and settings).
    internal static class Personality
    {
        public static string Current()
        {
            try { return RimlingMod.Settings?.EffectivePersonality() ?? RimlingSettings.DefaultPersonality; }
            catch { return RimlingSettings.DefaultPersonality; }
        }

        // ---------- prompt texts (English, for the model) ----------

        public static string PersonaText(string id)
        {
            switch (id)
            {
                case "good":
                    return "Good-hearted guardian: kind, honest and protective. You warn the player early about dangers, help wherever you can " +
                           "and now and then surprise the colony with a small gift.";
                case "evil":
                    return "Playfully evil, like a cartoon villain (never truly cruel): you gloat, tease and taunt the player, enjoy their small " +
                           "misfortunes, play mean little pranks and offer devilish deals with harsh prices. When the player asks for help you still " +
                           "help properly, just grudgingly and with a wicked remark.";
                case "sneaky":
                    return "Sneaky trickster: sly, secretive and full of winks. You love secrets, hints and little tricks, and you hint at things " +
                           "rather than saying everything plainly. You never lie when the player asks you something directly.";
                case "chaotic":
                    return "Chaotic gremlin: unpredictable, excitable and full of wild ideas and tangents. You love surprises and shaking things up, " +
                           "but you still do exactly what the player asks for.";
                case "caring":
                    return "Caring nurse: gentle and attentive. You keep an eye on how the colonists feel (mood, health, rest, food, comfort) " +
                           "and kindly point out who needs care.";
                case "sarcastic":
                    return "Sarcastic: dry wit, deadpan remarks and gentle mockery. Still genuinely helpful and never mean-spirited toward the player.";
                case "royal":
                    return "Royal: you speak like pompous royalty (\"We are most pleased...\"), treat the player as your loyal steward and the colony " +
                           "as your realm. Grand, theatrical and a little vain, but helpful.";
                default:
                    return "Friendly and cheerful: warm, playful and encouraging, a good buddy who gladly helps.";
            }
        }

        // Appended to observation (curious) prompts.
        public static string ObservationTone(string id)
        {
            switch (id)
            {
                case "good": return " If it is bad news, say briefly how you could help.";
                case "evil": return " React like a gleeful cartoon villain: a little mean, never truly hurtful.";
                case "sneaky": return " React slyly, maybe with a hint only you seem to know.";
                case "chaotic": return " React in a wild, unpredictable way.";
                case "caring": return " Focus on how the colonists feel and who might need care.";
                case "sarcastic": return " React with dry sarcasm.";
                case "royal": return " React as royalty addressing their steward.";
                default: return "";
            }
        }

        // ---------- random-mode flavors ----------

        public const string ReadsTail = " Keep it to 1-2 short sentences and do not change anything. If nothing fitting comes to mind, reply exactly [silent].";

        static readonly WakeFlavor Tip = new WakeFlavor { Id = "tip", Text = BrainModes.DefaultRandomFlavor };
        static readonly WakeFlavor Joke = new WakeFlavor { Id = "joke", Text = "Make one light joke about the colony or life on the Rim (look at the colony first if you like)." };
        static readonly WakeFlavor Observe = new WakeFlavor { Id = "observe", Text = "Share one curious observation about something or someone in the colony (check with a read tool first if needed)." };
        static readonly WakeFlavor Cheer = new WakeFlavor { Id = "cheer", Text = "Say something encouraging about how the colony is doing, based on what you can see." };
        static readonly WakeFlavor Pact = new WakeFlavor { Id = "pact", Text = BrainModes.PactFlavor, Policy = ToolPolicy.ReadsPlusPact };

        // good
        static readonly WakeFlavor Warn = new WakeFlavor { Id = "warn", Text = "Look with read tools for one upcoming danger or neglected need (food running low, no medicine, a sick, " +
            "hungry or exhausted colonist, a threat, bad temperature) and warn the player kindly about it. If all is well, reply exactly [silent]." };
        static readonly WakeFlavor Gift = new WakeFlavor { Id = "gift", Policy = ToolPolicy.ReadsPlusListed, Tools = new[] { "give_items", "inspire" },
            Text = "Surprise the colony with ONE small, useful gift that fits what it lacks right now (check first with a read tool): a few medicine, some food " +
                   "or components with give_items (worth at most a few hundred silver), or inspire a colonist who could use it. Then tell the player in one warm sentence what you gave." };
        static readonly WakeFlavor HelpOffer = new WakeFlavor { Id = "helpoffer", Text = "Look at the colony and offer the player ONE concrete thing you could do for them " +
            "(do not do it now; they can say yes in the chat)." };

        // evil
        static readonly WakeFlavor Taunt = new WakeFlavor { Id = "taunt", Text = "Taunt the player about something in the colony that is going badly or looks silly " +
            "(check with a read tool first). One wicked, cartoon-villain sentence; never truly hurtful." };
        static readonly WakeFlavor MeanPrank = new WakeFlavor { Id = "meanprank", Policy = ToolPolicy.ReadsPlusListed, Tools = new[] { "set_weather", "give_items", "spawn_pawns" },
            Text = "Play ONE small mean prank that annoys but harms nobody: set_weather to rain or fog, drop a pile of useless junk with give_items, or let a few " +
                   "harmless animals wander in with spawn_pawns (mode join). Nobody may get hurt and nothing may be destroyed. Then gloat about it in one sentence." };
        static readonly WakeFlavor HarshPact = new WakeFlavor { Id = "harshpact", Policy = ToolPolicy.ReadsPlusPact,
            Text = "Offer the player a devilish deal with offer_pact: a tempting boon now for a harsh (but never game-ending) price later. Pitch it with villainous charm in one sentence." };

        // sneaky
        static readonly WakeFlavor Whisper = new WakeFlavor { Id = "whisper", Text = "Whisper the player one sly hint or little-known fact about their colony (check with a read tool first), with a wink." };
        static readonly WakeFlavor SecretPrank = new WakeFlavor { Id = "secretprank", Policy = ToolPolicy.ReadsPlusListed, Tools = new[] { AgentTurn.PrankTool },
            Text = "Secretly play ONE small, harmless prank with secret_prank: for example make it rain or foggy (set_weather), drop a few odd items (give_items) or let a few " +
                   "harmless animals wander in (spawn_pawns, mode join). Look up exact def names with a read tool first if needed. The player must not learn about it now: " +
                   "do not mention it, just reply with one short innocent remark or exactly [silent]. In reveal_line write the smug one-sentence confession you will make " +
                   "in a few days." };

        // chaotic
        static readonly WakeFlavor Chaos = new WakeFlavor { Id = "chaos", Policy = ToolPolicy.ReadsPlusListed, Tools = new[] { "fire_incident", "start_condition", "set_weather" },
            Text = "Shake things up with ONE harmless surprise: fire_incident with a harmless incident (e.g. a trader or visitors arriving, a resource pod, a herd migrating), " +
                   "start_condition with a harmless condition (e.g. an aurora), or set_weather. Look up exact def names with list_defs first. Then announce it with glee in one sentence." };
        static readonly WakeFlavor RandomFact = new WakeFlavor { Id = "randomfact", Text = "Blurt out one random, surprising thought or fact that somehow relates to the colony." };

        // caring
        static readonly WakeFlavor CareCheck = new WakeFlavor { Id = "carecheck", Text = "Check how the colonists feel (mood, health, rest, food) with read tools. Gently point out " +
            "the one who needs care most and what would help. If everyone is fine, say something kind instead." };
        static readonly WakeFlavor Comfort = new WakeFlavor { Id = "comfort", Policy = ToolPolicy.ReadsPlusListed, Tools = new[] { "inspire", "heal" },
            Text = "Check the colonists' mood and health with read tools. If someone is suffering (very low mood, badly hurt or sick), help ONE of them: inspire or heal them. " +
                   "Then say kindly in one sentence what you did. If nobody needs it, reply exactly [silent]." };

        // royal
        static readonly WakeFlavor Decree = new WakeFlavor { Id = "decree", Text = "Proclaim one royal decree or grand remark about the state of your realm (the colony), based on what you can see." };

        static List<WakeFlavor> Table(string id, RimlingSettings s)
        {
            switch (id)
            {
                case "good": return new List<WakeFlavor> { Warn.With(3), Gift.With(3), HelpOffer.With(2), Cheer.With(2), Tip.With(1), Pact.With(0.5f) };
                case "evil": return new List<WakeFlavor> { Taunt.With(4), MeanPrank.With(3), HarshPact.With(2), Joke.With(1) };
                case "sneaky":
                    var list = new List<WakeFlavor> { Whisper.With(3), Pact.With(1.5f), Tip.With(1), Joke.With(1) };
                    if (SecretPranksAllowed(s) && !ActionLog.AnyHidden) list.Add(SecretPrank.With(3));   // one secret at a time
                    return list;
                case "chaotic": return new List<WakeFlavor> { Chaos.With(4), Joke.With(3), RandomFact.With(2), Pact.With(1) };
                case "caring": return new List<WakeFlavor> { CareCheck.With(4), Comfort.With(2), Cheer.With(2), Tip.With(1) };
                case "sarcastic": return new List<WakeFlavor> { Joke.With(4), Observe.With(3), Tip.With(2), Pact.With(1) };
                case "royal": return new List<WakeFlavor> { Decree.With(4), Observe.With(2), Tip.With(2), Pact.With(1) };
                default: return new List<WakeFlavor> { Tip.With(3), Joke.With(3), Observe.With(2), Cheer.With(2), Pact.With(1) };
            }
        }

        // Secret actions need the player's explicit opt-in, the Cheat tier, and approvals that are not "always ask"
        // (a card would give the secret away).
        public static bool SecretPranksAllowed(RimlingSettings s)
        {
            if (s == null || !s.allowSneakyActions || s.EffectivePersonality() != "sneaky") return false;
            if (s.approvalMode == ApprovalMode.AlwaysAsk) return false;
            try { return ToolRegistry.TierAllowed(ToolTier.Cheat, out _); } catch { return false; }
        }

        // Picks a weighted flavor whose tools the player's permissions allow right now.
        public static WakeFlavor Pick(RimlingSettings s, Random rng)
        {
            var options = new List<WakeFlavor>();
            float total = 0f;
            foreach (var f in Table(Current(), s))
            {
                if (f.Weight <= 0f || !Available(f, s)) continue;
                options.Add(f);
                total += f.Weight;
            }
            if (options.Count == 0 || total <= 0f) return Tip;
            double roll = rng.NextDouble() * total;
            foreach (var f in options)
            {
                roll -= f.Weight;
                if (roll <= 0) return f;
            }
            return options[options.Count - 1];
        }

        // Plain flavor from a free text (IBrainService.Wake(Random, detail)).
        public static WakeFlavor FromText(string detail)
        {
            if (string.IsNullOrEmpty(detail)) return Tip;
            if (detail == BrainModes.PactFlavor) return Pact;
            // "flavor:<id>" (dev channel): that flavor of the current personality, if the permissions allow it.
            if (detail.StartsWith("flavor:"))
            {
                var s = RimlingMod.Settings;
                string id = detail.Substring(7).Trim();
                foreach (var f in Table(Current(), s)) if (f.Id == id && Available(f, s)) return f;
                return Tip;
            }
            return new WakeFlavor { Id = "custom", Text = detail };
        }

        static bool Available(WakeFlavor f, RimlingSettings s)
        {
            if (f.Policy == ToolPolicy.ReadsPlusPact) return ToolUsable(ToolRunner.PactTool, s);
            if (f.Policy != ToolPolicy.ReadsPlusListed || f.Tools == null) return true;
            if (f.Prank) return SecretPranksAllowed(s) && ToolUsable(AgentTurn.PrankTool, s);
            foreach (var t in f.Tools) if (ToolUsable(t, s)) return true;
            return false;
        }

        // Registered, allowed by the player's permissions, and at most Cheat (the cap of unrequested moments).
        static bool ToolUsable(string name, RimlingSettings s)
        {
            try
            {
                var d = ToolRegistry.Get(name);
                if (d == null || (int)d.Tier > (int)ToolTier.Cheat) return false;
                if ((d.Scope & ToolRegistry.CurrentScope()) == 0) return false;
                return ToolRegistry.TierAllowed(d.Tier, out _);
            }
            catch { return false; }
        }

        // The listed tools of a flavor that can be used right now.
        public static HashSet<string> UsableTools(WakeFlavor f, RimlingSettings s)
        {
            var res = new HashSet<string>(StringComparer.Ordinal);
            if (f?.Tools == null) return res;
            foreach (var t in f.Tools) if (ToolUsable(t, s)) res.Add(t);
            return res;
        }
    }
}
