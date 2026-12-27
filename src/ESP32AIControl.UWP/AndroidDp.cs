using System;

namespace ESP32AIControl.UWP
{
    /// <summary>
    /// Android-compatible unit conversion. Geometry uses dp and display density
    /// only; text uses Android sp, the app's compatibility factor and user preference.
    /// </summary>
    internal static class AndroidDp
    {
        // No additional compatibility reduction: 1 Android sp maps to 1 UWP effective unit.
        public const double TextScaleCompatibility = 1.0;

        public static double DensityScale
        {
            get { return AndroidLikeDimensions.DpToViewScale; }
        }

        public static double ToView(double dp)
        {
            return dp * DensityScale;
        }

        public static double ToSp(double sp, double userFontScale = 1.0, double androidFontScale = 1.0)
        {
            double user = IsFinitePositive(userFontScale) ? userFontScale : 1.0;
            double system = IsFinitePositive(androidFontScale) ? androidFontScale : 1.0;
            // UWP FontSize is in effective view-independent units. Windows' own
            // accessibility text enlargement is disabled on app text elements.
            return sp * user * system;
        }

        private static bool IsFinitePositive(double value)
        {
            return !Double.IsNaN(value) && !Double.IsInfinity(value) && value > 0;
        }
    }
}