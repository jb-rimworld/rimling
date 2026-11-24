using Rimling.Core;
using UnityEngine;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // The honest one-line state of the connection for the status line of the settings and the empty chat. For the
    // subscription path it comes from what Rimling knows about the program (found? signed in? key? OK given?),
    // not just from "a path was chosen".
    public static class ConnectionStatus
    {
        // Text for a subscription path that cannot work yet; null when nothing is known against it.
        public static string CliProblem(RimlingSettings s)
        {
            if (s == null || s.billingPath != BillingPath.Cli) return null;
            string name = CliProgramName(s.cliKind);
            switch (CliHealth.StateFor(s))
            {
                case CliState.ProgramMissing: return T("Rimling.Up.Status.CliMissing", name);
                case CliState.NotLoggedIn: return T("Rimling.Up.Status.CliLogin", name);
                case CliState.NeedsKey: return T("Rimling.Up.Status.CliKey", name);
                case CliState.NeedsConsent: return T("Rimling.Up.Status.CliConsent", name);
                default: return null;
            }
        }

        public static Color ColorFor(RimlingSettings s)
        {
            if (s == null) return Grey;
            if (s.billingPath == BillingPath.Cli)
            {
                switch (CliHealth.StateFor(s))
                {
                    case CliState.Ready: return Good;
                    case CliState.ProgramMissing: return Bad;
                    case CliState.Unknown: return Grey;
                    default: return Warn;
                }
            }
            return s.HasChatBackendConfigured() ? Good : Warn;
        }

        // Text and colour in one go for the top line of the settings.
        public static string Line(RimlingSettings s, string readyText)
        {
            string problem = CliProblem(s);
            if (problem != null) return problem;
            if (s != null && s.billingPath == BillingPath.Cli && CliHealth.StateFor(s) == CliState.Unknown)
                return readyText + "  " + T(CliHealth.IsChecking(s.cliKind) ? "Rimling.Up.Status.CliChecking" : "Rimling.Up.Status.CliUnchecked");
            return readyText;
        }
    }
}
