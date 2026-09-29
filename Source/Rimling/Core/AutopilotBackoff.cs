using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Rimling.Core
{
    // Autopilot backoff while no brain can answer: a provider limit (usage/rate limit, quota) or turns that fail at
    // once. Pure rules without game or Unity access (BrainModes applies them; PlanningChecks compiles this file).
    public static class AutopilotBackoff
    {
        public const string LimitKind = "provider_limit";
        public const string SpinKind = "error_spin";
        // Provider limit without a usable "try again at/in" hint: 5, 10, 20, then 60 minutes.
        public static readonly int[] LimitLadderSeconds = { 300, 600, 1200, 3600 };
        // SpinTurns autopilot turns in a row that each failed within SpinTurnSeconds (any cause): 30 s, 2 min, 5 min.
        public static readonly int[] SpinLadderSeconds = { 30, 120, 300 };
        public const int SpinTurns = 3;
        public const double SpinTurnSeconds = 3.0;
        // A provider hint is trusted between these bounds (a weekly plan limit resets within a week); a shorter one is
        // raised to the minimum, a longer or stale one is ignored.
        public const double MinHintSeconds = 30;
        public const double MaxHintSeconds = 8 * 24 * 3600.0;

        public static int Step(int[] ladder, int step) => ladder[Math.Max(0, Math.Min(ladder.Length - 1, step))];

        public static TimeZoneInfo LocalZone()
        {
            try { return TimeZoneInfo.Local ?? TimeZoneInfo.Utc; } catch { return TimeZoneInfo.Utc; }
        }

        // Seconds until the provider says it answers again ("try again at Oct 4th, 2026 12:30 PM", "retry in 23s",
        // "resets in 2h 5m", "reset at 3pm", "limit reached|1759577400", ISO times). Times without a zone are the
        // player's local time (zone). null: no hint, unparsable, already past or implausibly far away.
        public static double? RetryDelaySeconds(string text, DateTime nowUtc, TimeZoneInfo zone)
        {
            return TryParse(text, nowUtc, zone, out double seconds, out _) ? seconds : (double?)null;
        }

        // The provider's own retry phrase, for showing it next to a translated limit message; null when none parses.
        public static string HintPhrase(string text, DateTime nowUtc, TimeZoneInfo zone)
        {
            return TryParse(text, nowUtc, zone, out _, out string phrase) ? phrase : null;
        }

        static readonly Regex Epoch = new Regex(@"(?:limit reached\||resets?_?at[""']?\s*[:=]\s*)(?<e>\d{10})(?<ms>\d{3})?(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // Only the lead words: the text after them is cut separately, so a failed "try again later" never hides a later hint.
        static readonly Regex Lead = new Regex(@"\b(?:try(?:ing)?\s+again|retry(?:ing)?|resets?|renews?|available\s+again)\b[\s:-]*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex RestEnd = new Regex(@"[\r\n;()\[\]]|[.!?](?=\s|$)", RegexOptions.Compiled);
        const string Units = @"milliseconds?|ms|days?|d|hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s";
        static readonly Regex Relative = new Regex(@"^(?:in|after|within)[\s:]+(?:about\s+|approximately\s+|~)?(?<d>(?:\d+(?:[.,]\d+)?\s*(?:" + Units + @")(?![a-z])[\s,]*(?:and\s+)?)+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Unit = new Regex(@"(?<n>\d+(?:[.,]\d+)?)\s*(?<u>" + Units + @")(?![a-z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex BareSeconds = new Regex(@"^(?:in|after)[\s:]+(?<n>\d+(?:\.\d+)?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Preposition = new Regex(@"^(?:at|on|around|by|after)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Iso = new Regex(@"\b(?<y>\d{4})-(?<mo>\d{2})-(?<d>\d{2})(?:[T\s](?<h>\d{1,2}):(?<mi>\d{2})(?::(?<s>\d{2})(?:\.\d+)?)?)?\s*(?<z>Z|UTC|GMT|[+-]\d{2}:?\d{2})?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        const string Months = "jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec";
        static readonly Regex MonthDay = new Regex(@"\b(?<mon>" + Months + @")[a-z]*\.?\s+(?<day>\d{1,2})(?:st|nd|rd|th)?(?![\d:])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex DayMonth = new Regex(@"\b(?<day>\d{1,2})(?:st|nd|rd|th)?\s+(?:of\s+)?(?<mon>" + Months + @")[a-z]*\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Year = new Regex(@"\b(?<y>20\d{2})\b", RegexOptions.Compiled);
        static readonly Regex Time12 = new Regex(@"\b(?<h>\d{1,2})(?::(?<mi>\d{2}))?(?::\d{2})?\s*(?<ap>[ap])\.?m\b\.?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Time24 = new Regex(@"\b(?<h>\d{1,2}):(?<mi>\d{2})\b", RegexOptions.Compiled);
        static readonly Regex UtcWord = new Regex(@"\b(?:UTC|GMT)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        static bool TryParse(string text, DateTime nowUtc, TimeZoneInfo zone, out double seconds, out string phrase)
        {
            seconds = 0;
            phrase = null;
            if (string.IsNullOrEmpty(text)) return false;
            if (text.Length > 4000) text = text.Substring(0, 4000);
            zone = zone ?? TimeZoneInfo.Utc;
            nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
            try
            {
                var e = Epoch.Match(text);
                if (e.Success && long.TryParse(e.Groups["e"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long unix)
                    && Accept((UnixEpoch.AddSeconds(unix) - nowUtc).TotalSeconds, out seconds))
                {
                    var local = TimeZoneInfo.ConvertTimeFromUtc(UnixEpoch.AddSeconds(unix), zone);
                    phrase = "resets at " + local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    return true;
                }
                foreach (Match m in Lead.Matches(text))
                {
                    int from = m.Index + m.Length;
                    string rest = text.Substring(from, Math.Min(80, text.Length - from));
                    var end = RestEnd.Match(rest);
                    if (end.Success) rest = rest.Substring(0, end.Index);
                    rest = rest.Trim().TrimEnd(',', ':', '-', ' ');
                    if (rest.Length == 0) continue;
                    double? found = RelativeSeconds(rest) ?? AbsoluteSeconds(rest, nowUtc, zone);
                    if (!found.HasValue || !Accept(found.Value, out seconds)) continue;
                    phrase = (m.Value.TrimEnd(' ', ':', '-') + " " + rest).Trim();
                    return true;
                }
            }
            catch (Exception) { }   // tolerant: an odd text is "no hint", never an error
            seconds = 0;
            phrase = null;
            return false;
        }

        static bool Accept(double s, out double seconds)
        {
            seconds = s;
            return s > 0 && s <= MaxHintSeconds && !double.IsNaN(s);
        }

        static double? RelativeSeconds(string rest)
        {
            var bare = BareSeconds.Match(rest);
            if (bare.Success) return Number(bare.Groups["n"].Value);   // HTTP Retry-After style: plain seconds
            var m = Relative.Match(rest);
            if (!m.Success) return null;
            double total = 0;
            foreach (Match u in Unit.Matches(m.Groups["d"].Value))
            {
                double n = Number(u.Groups["n"].Value);
                string unit = u.Groups["u"].Value.ToLowerInvariant();
                if (unit.StartsWith("ms") || unit.StartsWith("milli")) total += n / 1000.0;
                else if (unit.StartsWith("d")) total += n * 86400;
                else if (unit.StartsWith("h")) total += n * 3600;
                else if (unit.StartsWith("m")) total += n * 60;
                else total += n;
            }
            return total > 0 ? total : (double?)null;
        }

        static double Number(string s) => double.Parse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture);

        static double? AbsoluteSeconds(string rest, DateTime nowUtc, TimeZoneInfo zone)
        {
            rest = Preposition.Replace(rest, "");
            var iso = Iso.Match(rest);
            if (iso.Success)
            {
                var local = new DateTime(Int(iso, "y"), Int(iso, "mo"), Int(iso, "d"), iso.Groups["h"].Success ? Int(iso, "h") : 0,
                    iso.Groups["mi"].Success ? Int(iso, "mi") : 0, iso.Groups["s"].Success ? Int(iso, "s") : 0);
                string z = iso.Groups["z"].Value.ToUpperInvariant();
                DateTime utc;
                if (z.Length == 0) utc = ToUtc(local, zone);
                else if (z == "Z" || z == "UTC" || z == "GMT") utc = local;
                else
                {
                    string digits = z.Replace(":", "");
                    int sign = digits[0] == '-' ? -1 : 1;
                    var offset = new TimeSpan(int.Parse(digits.Substring(1, 2), CultureInfo.InvariantCulture), int.Parse(digits.Substring(3, 2), CultureInfo.InvariantCulture), 0);
                    utc = local - TimeSpan.FromTicks(sign * offset.Ticks);
                }
                return (utc - nowUtc).TotalSeconds;
            }
            if (UtcWord.IsMatch(rest)) zone = TimeZoneInfo.Utc;
            var localNow = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
            int? month = null, day = null, year = null, hour = null, minute = null;
            var md = MonthDay.Match(rest);
            if (!md.Success) md = DayMonth.Match(rest);
            if (md.Success) { month = MonthIndex(md.Groups["mon"].Value); day = Int(md, "day"); }
            var y = Year.Match(rest);
            if (y.Success) year = Int(y, "y");
            var t = Time12.Match(rest);
            if (t.Success)
            {
                int h = Int(t, "h");
                if (h < 1 || h > 12) return null;
                bool pm = char.ToLowerInvariant(t.Groups["ap"].Value[0]) == 'p';
                hour = h % 12 + (pm ? 12 : 0);
                minute = t.Groups["mi"].Success ? Int(t, "mi") : 0;
            }
            else
            {
                t = Time24.Match(rest);
                if (t.Success) { hour = Int(t, "h"); minute = Int(t, "mi"); }
            }
            if (!month.HasValue && !hour.HasValue) return null;
            if ((hour ?? 0) > 23 || (minute ?? 0) > 59) return null;
            DateTime at = month.HasValue
                ? new DateTime(year ?? localNow.Year, month.Value, day.Value, hour ?? 0, minute ?? 0, 0)
                : localNow.Date.AddHours(hour.Value).AddMinutes(minute.Value);
            DateTime when = ToUtc(at, zone);
            if (when <= nowUtc)
            {
                // A clock time alone that lies well in the past means tomorrow ("resets 1am" said at 23:50); a date
                // without a year early in the year after. A time only just passed is a stale hint: ignore it.
                if (!month.HasValue && (nowUtc - when).TotalHours > 12) when = ToUtc(at.AddDays(1), zone);
                else if (month.HasValue && !year.HasValue && (nowUtc - when).TotalDays > 1) when = ToUtc(at.AddYears(1), zone);
                else return null;
            }
            return (when - nowUtc).TotalSeconds;
        }

        static int Int(Match m, string group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);

        static readonly string[] MonthNames = Months.Split('|');
        static int MonthIndex(string name) => Array.IndexOf(MonthNames, name.Substring(0, 3).ToLowerInvariant()) + 1;

        static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
        {
            local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            try { return TimeZoneInfo.ConvertTimeToUtc(local, zone); }
            catch (ArgumentException) { return DateTime.SpecifyKind(local - zone.BaseUtcOffset, DateTimeKind.Utc); }   // DST gap
        }
    }

    public enum BackoffTurnResult { Good, Error, Other }
    public enum BackoffChange { None, Started, Extended, Ended }

    // One autopilot's backoff ladders. Times are real seconds on the caller's clock (PlanBroker.RealtimeApprox).
    public sealed class AutopilotBackoffState
    {
        public double Until;            // the backoff is active while now < Until; 0 = none
        public double StartedAt;
        public string Kind;             // AutopilotBackoff.LimitKind / SpinKind of the current or last backoff
        public double LastSeconds;      // length of the last start/extension
        public bool FromHint;           // ... taken from the provider's own retry hint
        public int LimitStep, SpinStep; // next rung of each ladder; a good turn resets them
        public int FastErrors;          // autopilot turns in a row that failed within SpinTurnSeconds
        public bool Notified;           // the player was told in this episode (until a good turn or a reset)
        public string EndReason;

        public bool Active(double now) => Until > now;

        public void Reset()
        {
            Until = StartedAt = LastSeconds = 0;
            Kind = EndReason = null;
            FromHint = Notified = false;
            LimitStep = SpinStep = FastErrors = 0;
        }

        // The backoff time is over: the next autopilot turn is the probe. The ladders stay until a good turn.
        public bool Expire(double now)
        {
            if (Until <= 0 || now < Until) return false;
            End("expired");
            return true;
        }

        public void End(string reason)
        {
            Until = 0;
            EndReason = reason;
        }

        // A finished turn. autopilot: an autopilot turn (else a chat turn); turnSeconds: how long it ran; limit: the
        // error is a provider limit; hintSeconds: the provider's parsed retry delay, if any.
        public BackoffChange OnTurnEnd(bool autopilot, BackoffTurnResult result, double turnSeconds, bool limit, double? hintSeconds, double now)
        {
            bool active = Active(now);
            if (result == BackoffTurnResult.Good)
            {
                // A brain answered: the provider limit is over. A spin backoff only ends with a good autopilot turn.
                LimitStep = 0;
                if (autopilot) { SpinStep = 0; FastErrors = 0; }
                bool ends = active && (autopilot || Kind == AutopilotBackoff.LimitKind);
                if (autopilot || Kind == AutopilotBackoff.LimitKind || !active) Notified = false;
                if (!ends) return BackoffChange.None;
                End("good_turn");
                return BackoffChange.Ended;
            }
            if (result == BackoffTurnResult.Other)
            {
                if (autopilot) FastErrors = 0;   // cancelled/budget: not a failure in a row
                return BackoffChange.None;
            }
            if (limit)
            {
                if (autopilot) FastErrors = 0;
                bool hinted = hintSeconds.HasValue && hintSeconds.Value > 0;
                double hint = hinted ? Math.Max(AutopilotBackoff.MinHintSeconds, Math.Min(AutopilotBackoff.MaxHintSeconds, hintSeconds.Value)) : 0;
                if (active && Kind == AutopilotBackoff.LimitKind)
                {
                    // Nothing new was tried (the autopilot waits; this was a chat turn): a newer hint may only move it later.
                    if (!hinted || now + hint <= Until) return BackoffChange.None;
                    Set(AutopilotBackoff.LimitKind, hint, true, now);
                    return BackoffChange.Extended;
                }
                double seconds = hinted ? hint : AutopilotBackoff.Step(AutopilotBackoff.LimitLadderSeconds, LimitStep++);
                if (active && now + seconds <= Until) return BackoffChange.None;
                Set(AutopilotBackoff.LimitKind, seconds, hinted, now);
                return active ? BackoffChange.Extended : BackoffChange.Started;
            }
            if (!autopilot) return BackoffChange.None;
            if (turnSeconds > AutopilotBackoff.SpinTurnSeconds) { FastErrors = 0; return BackoffChange.None; }
            // The streak stays after a spin backoff: the next immediate failure takes the next rung at once.
            FastErrors++;
            if (FastErrors < AutopilotBackoff.SpinTurns || active) return BackoffChange.None;
            Set(AutopilotBackoff.SpinKind, AutopilotBackoff.Step(AutopilotBackoff.SpinLadderSeconds, SpinStep++), false, now);
            return BackoffChange.Started;
        }

        void Set(string kind, double seconds, bool fromHint, double now)
        {
            if (!Active(now)) StartedAt = now;
            Kind = kind;
            LastSeconds = seconds;
            FromHint = fromHint;
            Until = now + seconds;
            EndReason = null;
        }
    }
}
