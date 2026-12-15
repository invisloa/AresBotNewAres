using System.Globalization;
using System.Text.RegularExpressions;

namespace DriverScanTester.Services
{
    public static partial class MovementDesyncDetector
    {
        [GeneratedRegex(@"\A[ \t]*You['’]ve\s+moved\s+too\s+far\s+since\s+your\s+last\s+connection\s+to\s+the\s+server\.\s+Please\s+return\s+to\s*\(\s*([+-]?[0-9]+)\s*,\s*([+-]?[0-9]+)\s*\)\s+in\s+order\s+to\s+continue\s+moving\.\s*\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
        private static partial Regex WarningPattern();

        public static bool TryParseMovementDesync(string message, out int x, out int y)
        {
            x = y = 0;
            if (string.IsNullOrEmpty(message))
                return false;

            var match = WarningPattern().Match(message);
            if (!match.Success
                || !int.TryParse(match.Groups[1].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int targetX)
                || !int.TryParse(match.Groups[2].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int targetY))
                return false;

            x = targetX;
            y = targetY;
            return true;
        }
    }
}
