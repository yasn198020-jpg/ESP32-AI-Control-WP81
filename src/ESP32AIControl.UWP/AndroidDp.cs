using System;

namespace ESP32AIControl.UWP
{
    /// <summary>
    /// Android-compatible unit conversion. Geometry uses dp and display density
    /// only; text uses a fixed compatibility factor and the user's text-size preference.
    /// </summary>
    internal static class AndroidDp
    {
        // Render every existing sp value at the established compatibility size
        // without inheriting the Windows display scale.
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
            // UWP FontSize is already expressed in effective view-independent units.
            // Do not multiply by Windows LogicalDpi: that made identical Android sp
            // values render at different sizes on the PC and Windows 10 Mobile.
            return sp * user * system;
        }

        private static bool IsFinitePositive(double value)
        {
            return !Double.IsNaN(value) && !Double.IsInfinity(value) && value > 0;
        }
    }
}