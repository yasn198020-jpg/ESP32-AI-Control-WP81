using System;
using Windows.Graphics.Display;

namespace ESP32AIControl.UWP
{
    /// <summary>
    /// Converts Android dp-based layout metrics into the current UWP view-pixel
    /// coordinate space and reproduces LegacyOrientationLayout from app-kitkat.
    /// </summary>
    internal sealed class AndroidLikeDimensions
    {
        public double HeaderHeightDp { get; private set; }
        public double NavigationBarHeightDp { get; private set; }
        public double HeaderHeight { get; private set; }
        public double NavigationBarHeight { get; private set; }
        public double ChartHeight { get; private set; }
        public double ChartHeightDp { get; private set; }
        public double AvailableHeightDp { get; private set; }
        public bool IsLandscape { get; private set; }

        private AndroidLikeDimensions() { }

        /// <summary>
        /// Number of UWP XAML view pixels occupied by one Android dp.
        /// UWP LogicalDpi describes the effective coordinate space (96 DPI at
        /// 100%); Android dp is defined as 1/160 inch.
        /// </summary>
        public static double DpToViewScale
        {
            get
            {
                try
                {
                    double logicalDpi = DisplayInformation.GetForCurrentView().LogicalDpi;
                    if (IsFinitePositive(logicalDpi))
                        return logicalDpi / 160.0;

                    // Compatibility fallback for devices that do not report LogicalDpi.
                    var display = DisplayInformation.GetForCurrentView();
                    double rawDpi = display.RawDpiX;
                    double rawPixelsPerViewPixel = display.RawPixelsPerViewPixel;
                    if (IsFinitePositive(rawDpi) && IsFinitePositive(rawPixelsPerViewPixel))
                        return (rawDpi / 160.0) / rawPixelsPerViewPixel;
                }
                catch
                {
                    // Fall through to the safe 1:1 fallback.
                }

                return 1.0;
            }
        }

        /// <summary>
        /// Mirrors Android Configuration.orientation. Do not infer orientation
        /// from the app window's aspect ratio: split/narrow views can differ from
        /// the physical display orientation.
        /// </summary>
        public static bool GetIsLandscape(double fallbackWidth, double fallbackHeight)
        {
            try
            {
                var orientation = DisplayInformation.GetForCurrentView().CurrentOrientation;
                if ((orientation & (DisplayOrientations.Landscape | DisplayOrientations.LandscapeFlipped)) != 0)
                    return true;
                if ((orientation & DisplayOrientations.Portrait) != 0)
                    return false;
            }
            catch
            {
                // Use the measured viewport only if the platform orientation is unavailable.
            }

            return fallbackWidth > fallbackHeight;
        }

        public static AndroidLikeDimensions Calculate(
            double availableHeightViewPixels,
            double dpToViewScale,
            bool isLandscape)
        {
            double scale = IsFinitePositive(dpToViewScale) ? dpToViewScale : 1.0;
            // availableHeightViewPixels is the Page's client area, just as
            // Android screenHeightDp excludes status/navigation system decorations.
            double safeHeightDp = Math.Max(1.0, availableHeightViewPixels / scale);

            // Exact formulas and bounds from:
            // app-kitkat/.../LegacyOrientationLayout.kt (Android 5.1.1).
            double headerDp = Clamp(Math.Round(safeHeightDp * 0.055,
                MidpointRounding.AwayFromZero), 48, 56);
            double navigationDp = Clamp(Math.Round(safeHeightDp * 0.12,
                MidpointRounding.AwayFromZero), 72, 96);
            double chartDp = isLandscape
                ? Clamp(Math.Floor(safeHeightDp * 0.52), 150, 220)
                : 220;

            return new AndroidLikeDimensions
            {
                AvailableHeightDp = safeHeightDp,
                IsLandscape = isLandscape,
                HeaderHeightDp = headerDp,
                NavigationBarHeightDp = navigationDp,
                HeaderHeight = headerDp * scale,
                NavigationBarHeight = navigationDp * scale,
                ChartHeightDp = chartDp,
                ChartHeight = chartDp * scale
            };
        }

        private static bool IsFinitePositive(double value)
        {
            return !Double.IsNaN(value) && !Double.IsInfinity(value) && value > 0;
        }

        private static double Clamp(double value, double minimum, double maximum)
        {
            return Math.Max(minimum, Math.Min(maximum, value));
        }
    }
}
