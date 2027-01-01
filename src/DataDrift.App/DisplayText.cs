using DataDrift.Core;
using System.Globalization;
using System.Windows.Data;
namespace DataDrift.App;

public sealed class ResultTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        DifferenceKind kind => UserText.Difference(kind),
        ScanState state => UserText.State(state),
        _ => "未知"
    };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class PathTailConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string path) return value;

        // Leave room for the scrollbar and keep the distinguishing suffix of wide folder names.
        var tail = path.TrimEnd('\\');
        int limit = tail.TakeLast(16).All(char.IsAscii) ? 16 : 9;
        if (path.Length <= limit) return path;
        int start = tail.IndexOf('\\', Math.Max(0, tail.Length - limit));
        if (start > 0) return "…" + tail[start..];
        var elements = StringInfo.ParseCombiningCharacters(tail);
        return elements.Length <= limit ? tail : "…" + tail[elements[^limit]..];
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
