// Converters/InverseBoolConverter.cs
using System;
using System.Globalization;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Converters
{
	public sealed class InverseBoolConverter : IValueConverter
	{
		public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
		{
			var b = value as bool? ?? false;
			return !b;
		}

		public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
		{
			var b = value as bool? ?? false;
			return !b;
		}
	}
}