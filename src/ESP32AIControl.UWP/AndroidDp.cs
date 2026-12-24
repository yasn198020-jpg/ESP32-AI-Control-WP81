using System;

namespace ESP32AIControl.UWP
{
    /// <summary>
    /// Single conversion boundary for Android dp/sp values in the WP10 UI.
    /// Authored dimensions remain Android dp; this class converts them to UWP view pixels.
    /// User scale is uniform: 100% is the Android dp baseline.
    /// </summary>
    internal static class AndroidDp
    {
        public static double DensityScale
        {
            get { return AndroidLikeDimensions.DpToViewScale; }
        }

        public static double GetEffectiveScale(double userScale)
        {
            double user = IsFinitePositive(userScale) ? userScale : 1.0;
            return DensityScale * user;
        }

        public static double ToView(double dp, double userScale = 1.0)
        {
            return dp * GetEffectiveScale(userScale);
        }

        public static double ToSp(double sp, double userScale = 1.0, double androidFontScale = 0.85)
        {
            return sp * GetEffectiveScale(userScale) * androidFontScale;
        }

        private static bool IsFinitePositive(double value)
        {
            return !Double.IsNaN(value) && !Double.IsInfinity(value) && value > 0;
        }
    }
}
