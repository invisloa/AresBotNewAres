using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Data;

namespace DriverScanTester.Utils
{
    public sealed class WaypointCoordinateText : IValueConverter
    {
        internal static string Format(float value)
        {
            string text = value.ToString("R", CultureInfo.InvariantCulture);
            return text.Contains('.') || text.Contains('E') ? text : text + ".0";
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value is float coordinate ? Format(coordinate) : "";

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return value is string text &&
                float.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out float coordinate) &&
                float.IsFinite(coordinate)
                ? coordinate
                : DependencyProperty.UnsetValue;
        }
    }

    public sealed class WaypointCoordinateJsonConverter : JsonConverter<float?>
    {
        public override float? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetSingle();

        public override void Write(Utf8JsonWriter writer, float? value, JsonSerializerOptions options)
        {
            if (value is not float coordinate)
            {
                writer.WriteNullValue();
                return;
            }
            if (!float.IsFinite(coordinate))
                throw new JsonException("Waypoint coordinates must be finite.");
            writer.WriteRawValue(WaypointCoordinateText.Format(coordinate));
        }
    }
}
