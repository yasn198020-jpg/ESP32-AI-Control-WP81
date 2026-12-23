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
        public double HeaderHeight { get; private set; }
        public double NavigationBarHeight { get; private set; }
        public double ChartHeight { get; private set; }
        public double ChartHeightDp { get; private set; }
        public double AvailableHeightDp { get; private set; }
        public bool IsLandscape { get; private set; }

        private AndroidLikeDimensions() { }

        public static double DpToViewScale
        {
            get
            {
                try
                {
                    var display = DisplayInformation.GetForCurrentView();
                    double rawPixelsPerViewPixel = display.RawPixelsPerViewPixel;
                    double rawDpi = display.RawDpiX;
                    if (Double.IsNaN(rawPixelsPerViewPixel) ||
                        Double.IsInfinity(rawPixelsPerViewPixel) || rawPixelsPerViewPixel <= 0)
                        rawPixelsPerViewPixel = 1.0;
                    // Android dp = physical pixels / (densityDpi / 160).
                    // UWP view pixels = physical pixels / RawPixelsPerViewPixel.
                    // Therefore one Android dp occupies this many UWP view pixels.
                    if (Double.IsNaN(rawDpi) || Double.IsInfinity(rawDpi) || rawDpi <= 0)
                        rawDpi = 160.0;
                    return (rawDpi / 160.0) / rawPixelsPerViewPixel;
                }
                catch
                {
                    // Safe 1:1 fallback on devices that do not report physical DPI.
                    return 1.0;
                }
            }
        }

        public static AndroidLikeDimensions Calculate(
            double availableWidthViewPixels,
            double availableHeightViewPixels,
            double dpToViewScale)
        {
            double scale = dpToViewScale > 0 && !Double.IsNaN(dpToViewScale) &&
                !Double.IsInfinity(dpToViewScale) ? dpToViewScale : 1.0;
            double safeHeightDp = Math.Max(1.0, availableHeightViewPixels / scale);
            bool landscape = availableWidthViewPixels > availableHeightViewPixels;

            // Exact formulas and bounds from:
            // app-kitkat/.../LegacyOrientationLayout.kt (Android 5.1.1).
            double headerDp = Clamp(Math.Round(safeHeightDp * 0.055,
                MidpointRounding.AwayFromZero), 40, 56);
            double navigationDp = Clamp(Math.Round(safeHeightDp * 0.10,
                MidpointRounding.AwayFromZero), 60, 88);
            double chartDp = landscape
                ? Clamp(Math.Floor(safeHeightDp * 0.52), 150, 220)
                : 220;

            return new AndroidLikeDimensions
            {
                AvailableHeightDp = safeHeightDp,
                IsLandscape = landscape,
                HeaderHeight = headerDp * scale,
                NavigationBarHeight = navigationDp * scale,
                ChartHeightDp = chartDp,
                ChartHeight = chartDp * scale
            };
        }

        private static double Clamp(double value, double minimum, double maximum)
        {
            return Math.Max(minimum, Math.Min(maximum, value));
        }
    }
}
