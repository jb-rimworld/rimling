using System;
using System.Collections.Generic;
using System.Diagnostics;
using Rimling.Core;

namespace Rimling.Creature
{
    // Throttled logging for the creature: a problem that repeats every frame is logged at most once
    // per minute per key, so a broken texture or a bad mod interaction can never flood the log.
    internal static class CreatureLog
    {
        static readonly Dictionary<string, double> lastLogged = new Dictionary<string, double>();
        static readonly Stopwatch clock = Stopwatch.StartNew();

        static bool Allow(string key)
        {
            double now = clock.Elapsed.TotalSeconds;
            lock (lastLogged)
            {
                if (lastLogged.TryGetValue(key, out var t) && now - t < 60.0) return false;
                lastLogged[key] = now;
                return true;
            }
        }

        public static void Error(string where, Exception e)
        {
            if (Allow("E:" + where)) RLog.Exception("creature " + where, e);
        }

        public static void Warn(string key, string message)
        {
            if (Allow("W:" + key)) RLog.Warn("creature: " + message);
        }

        public static void Debug(string message) => RLog.Debug("creature: " + message);
    }

    // UI-only randomness. Deliberately NOT Verse.Rand, so the creature never disturbs the game's RNG.
    internal static class CreatureRng
    {
        static readonly Random rng = new Random();
        public static float Value => (float)rng.NextDouble();
        public static float Range(float min, float max) => min + (max - min) * (float)rng.NextDouble();
        public static int Range(int minInclusive, int maxExclusive) => rng.Next(minInclusive, maxExclusive);
        public static bool Chance(float p) => rng.NextDouble() < p;
    }
}
