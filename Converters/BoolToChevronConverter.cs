using System;
using System.Globalization;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Converters;

public class BoolToChevronConverter : IValueConverter
{
	public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
		=> (value is bool b && b) ? "⬇️" : "🔍"; // or "Hide"/"Show"
	public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
		=> throw new NotSupportedException();
}