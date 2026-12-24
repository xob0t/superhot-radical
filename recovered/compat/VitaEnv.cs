// Shared environment-variable parsing helpers for SHCompat (C# 5, zero hot-path overhead).
using System;
using System.Globalization;

namespace SHCompat
{
    internal static class VitaEnv
    {
        public static bool GetFlag(string name, bool defaultValue)
        {
            string env = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrEmpty(env))
                return defaultValue;
            if (env == "0" || string.Equals(env, "false", StringComparison.OrdinalIgnoreCase))
                return false;
            if (env == "1" || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
                return true;
            return defaultValue;
        }

        public static bool GetFlag(string primary, string fallback, bool defaultValue)
        {
            string env = Environment.GetEnvironmentVariable(primary);
            if (string.IsNullOrEmpty(env) && !string.IsNullOrEmpty(fallback))
                env = Environment.GetEnvironmentVariable(fallback);
            if (string.IsNullOrEmpty(env))
                return defaultValue;
            if (env == "0" || string.Equals(env, "false", StringComparison.OrdinalIgnoreCase))
                return false;
            if (env == "1" || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
                return true;
            return defaultValue;
        }

        public static bool TryGetInt(string name, out int value)
        {
            string env = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(env) &&
                int.TryParse(env.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                return true;
            value = 0;
            return false;
        }

        public static int GetInt(string name, int defaultValue, int min, int max)
        {
            int val;
            if (!TryGetInt(name, out val))
                return defaultValue;
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }

        public static int GetIntIfAtLeast(string name, int defaultValue, int minInclusive)
        {
            int val;
            return TryGetInt(name, out val) && val >= minInclusive ? val : defaultValue;
        }

        public static bool TryGetFloat(string name, out float value)
        {
            string env = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(env) &&
                float.TryParse(env.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return true;
            value = 0f;
            return false;
        }

        public static float GetFloat(string name, float defaultValue, float min, float max)
        {
            float val;
            if (!TryGetFloat(name, out val))
                return defaultValue;
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }

        public static float GetFloatGt(string name, float defaultValue, float minExclusive)
        {
            float val;
            return TryGetFloat(name, out val) && val > minExclusive ? val : defaultValue;
        }
    }
}
