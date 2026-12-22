namespace SqlLense.Ui
{
    /// <summary>
    /// Gauge motion tokens QuerySense uses. The kit has no C# output, so the values are copied here;
    /// GaugeMotionParityTests checks they equal motion.* in tools/gauge/tokens.json.
    /// </summary>
    public static class GaugeMotion
    {
        /// <summary>Gauge <c>loading-delay</c>: a loading label appears only after this long, so fast work never flickers.</summary>
        public const int LoadingDelay = 300;

        /// <summary>Gauge <c>loading-min</c>: once shown, a loading label stays up at least this long.</summary>
        public const int LoadingMin = 400;
    }
}
