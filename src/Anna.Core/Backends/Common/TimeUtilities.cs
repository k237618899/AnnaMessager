using System;

namespace Anna.Core.Backends.Common
{
    /// <summary>
    /// netstandard1.4-compatible Unix timestamp helpers.
    /// </summary>
    internal static class TimeUtilities
    {
        private static readonly DateTimeOffset UnixEpoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public static DateTimeOffset FromUnixSeconds(double seconds)
        {
            if (seconds <= 0) return DateTimeOffset.UtcNow;
            return UnixEpoch.AddSeconds(seconds);
        }

        public static DateTimeOffset FromUnixSeconds(long seconds)
        {
            if (seconds <= 0) return DateTimeOffset.UtcNow;
            return UnixEpoch.AddSeconds(seconds);
        }
    }
}
