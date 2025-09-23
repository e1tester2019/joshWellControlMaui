// Converters/BoolToColorConverter.cs

using System;
using System.Globalization;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;

namespace JoshWellControl.Converters;

public sealed class BoolToColorConverter : IValueConverter
{
	// parameter: "TrueColor,FalseColor" (e.g., "Green,Red")
	public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
	{
		var parts = (parameter as string)?.Split(',') ?? new[] { "Green", "Red" };
		var trueColor = parts[0];
		var falseColor = parts.Length > 1 ? parts[1] : "Red";
		bool b = value is bool bv && bv;
		return Color.FromArgb(b ? trueColor : falseColor);
	}
	public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) 
		=> throw new NotImplementedException();
}