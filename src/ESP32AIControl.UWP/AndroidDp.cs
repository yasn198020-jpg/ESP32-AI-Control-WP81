using System;

namespace ESP32AIControl.UWP
{
    /// <summary>
    /// Android-compatible unit conversion. Geometry uses dp and display density
    /// only; text uses sp, display density, and the user's text-size preference.
    /// </summary>
    internal static class AndroidDp
    {
        // Render every existing sp value at half its current size without changing dp geometry.
        public const double TextScaleCompatibility = 0.2125;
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
            return sp * DensityScale * user * system;
        }

        private static bool IsFinitePositive(double value)
        {
            return !Double.IsNaN(value) && !Double.IsInfinity(value) && value > 0;
        }
    }
}
