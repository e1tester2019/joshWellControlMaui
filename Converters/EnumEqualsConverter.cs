namespace JoshWellControl.Converters;

using System;
using System.Globalization;
using Microsoft.Maui.Controls;

public class EnumEqualsConverter : IValueConverter
{
	public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
		=> value != null && parameter != null && value.Equals(parameter);

	public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
		=> (bool)value ? parameter : Binding.DoNothing;
}