using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Llm
{
    // Picks the chat backend for the configured billing path and keeps the spending ledger
    // that the hourly/daily caps are checked against.
    public sealed class LlmService : ILlmService
    {
        public static LlmService Instance { get; private set; }

        readonly SpendLedger ledger = new SpendLedger();
        readonly HashSet<string> handedOut = new HashSet<string>();
        DateTime lastCapLog = DateTime.MinValue;

        public LlmService() { Instance = this; }

        public SpendLedger Ledger => ledger;

        // Backend id the Cli module registers for a CLI kind. For the round-2 kinds the first registered of a few
        // spellings wins, so this stays in step with the Cli module's ids (falls back to the first spelling).
        public static string CliBackendId(CliKind kind)
        {
            switch (kind)
            {
                case CliKind.ClaudeCode: return "claude_code";
                case CliKind.Codex: return "codex";
                case CliKind.Antigravity: return "agy";
                case CliKind.QwenCode: return FirstRegistered("qwen_code", "qwen", "qwencode");
                case CliKind.ClaudeCompatible: return FirstRegistered("claude_compat", "claude_compatible", "compat");
                default: return "claude_code";
            }
        }

        static string FirstRegistered(params string[] ids)
        {
            foreach (var id in ids) if (LlmBackends.Has(id)) return id;
            return ids[0];
        }

        static string CliDisplayName(CliKind kind)
        {
            switch (kind)
            {
                case CliKind.Codex: return "Codex";
                case CliKind.Antigravity: return "Antigravity";
                case CliKind.QwenCode: return "Qwen Code";
                case CliKind.ClaudeCompatible: return LlmText.Get("Rimling.Llm.Cli.ClaudeCompatible");
                default: return "Claude Code";
            }
        }

        public ILlmBackend GetChatBackend(out ILlmBackend fallback, out string whyNot)
        {
            fallback = null;   // OpenRouter falls back internally; custom/CLI have no second backend.
            whyNot = null;
            try
            {
                var s = RimlingMod.Settings;
                if (s == null) { whyNot = LlmText.Get("Rimling.Llm.Err.NotSetUp"); return null; }
                string id;
                switch (s.billingPath)
                {
                    case BillingPath.OpenRouter: id = "openrouter"; break;
                    case BillingPath.Custom: id = "custom"; break;
                    case BillingPath.Cli:
                        id = CliBackendId(s.cliKind);
                        if (!LlmBackends.Has(id)) { whyNot = LlmText.Get("Rimling.Llm.Err.CliMissing", CliDisplayName(s.cliKind)); return null; }
                        break;
                    default:
                        whyNot = LlmText.Get("Rimling.Llm.Err.NotSetUp");
                        return null;
                }
                var backend = LlmBackends.Get(id);
                if (backend == null) { whyNot = LlmText.Get("Rimling.Llm.Err.NotSetUp"); return null; }
                lock (handedOut) handedOut.Add(id);
                if (!backend.IsReady(out var why))
                {
                    whyNot = string.IsNullOrEmpty(why) ? LlmText.Get("Rimling.Llm.Err.NotSetUp") : why;
                    return null;
                }
                return backend;
            }
            catch (Exception e)
            {
                RLog.Exception("GetChatBackend", e);
                whyNot = LlmText.Get("Rimling.Llm.Err.Unexpected", e.Message);
                return null;
            }
        }

        public void ResetSessions()
        {
            List<string> ids;
            lock (handedOut) ids = new List<string>(handedOut);
            foreach (var id in ids)
            {
                try { LlmBackends.Get(id)?.Reset(); }
                catch (Exception e) { RLog.Exception("reset backend " + id, e); }
            }
        }

        public void ShutdownAll()
        {
            try { LlmBackends.ShutdownAll(); } catch (Exception e) { RLog.Exception("shutdown backends", e); }
            lock (handedOut) handedOut.Clear();
            ledger.FlushIfDirty(true);
        }

        // ---------- spending ----------
        public double SpentLastHourUsd => ledger.LastHour();
        public double SpentTodayUsd => ledger.Today();

        public void RecordSpend(double usd, string purpose)
        {
            if (usd <= 0 || double.IsNaN(usd) || double.IsInfinity(usd)) return;
            ledger.Record(usd, purpose);
            RLog.Debug("spent $" + usd.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) + " (" + (purpose ?? "?") + "), last hour $" +
                       SpentLastHourUsd.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture));
        }

        // Caps for paid API calls (OpenRouter/custom and their voice engines; CLI subscriptions are not capped).
        // A negative cap means "no limit"; 0 means "no spending allowed".
        // Returns false with a plain-language error that starts with "budget_reached: ".
        public bool CheckBudget(string purpose, out string error) => CheckBudget(purpose, 0, out error);

        // pendingUsd: money a still running request has (probably) spent but not recorded yet (metered CLI turns).
        public bool CheckBudget(string purpose, double pendingUsd, out string error)
        {
            error = null;
            var s = RimlingMod.Settings;
            if (s == null) return true;
            double pending = Math.Max(0, pendingUsd);
            double hour = SpentLastHourUsd + pending, day = SpentTodayUsd + pending;
            if (s.capUsdPerHour >= 0 && hour >= s.capUsdPerHour - 1e-9)
                error = LlmText.Get("Rimling.Llm.Err.BudgetHour", LlmText.Usd(hour), LlmText.Usd(s.capUsdPerHour));
            else if (s.capUsdPerDay >= 0 && day >= s.capUsdPerDay - 1e-9)
                error = LlmText.Get("Rimling.Llm.Err.BudgetDay", LlmText.Usd(day), LlmText.Usd(s.capUsdPerDay));
            else if (purpose == "autopilot" && s.autopilotCapUsdPerHour >= 0)
            {
                double ap = ledger.LastHourFor("autopilot") + pending;
                if (ap >= s.autopilotCapUsdPerHour - 1e-9)
                    error = LlmText.Get("Rimling.Llm.Err.BudgetAutopilot", LlmText.Usd(ap), LlmText.Usd(s.autopilotCapUsdPerHour));
            }
            if (error == null) return true;
            error = "budget_reached: " + error;
            if ((DateTime.UtcNow - lastCapLog).TotalSeconds > 60)
            {
                lastCapLog = DateTime.UtcNow;
                RLog.Msg("spending cap reached; paid requests are paused (" + (purpose ?? "?") + ").");
            }
            return false;
        }
    }
}
