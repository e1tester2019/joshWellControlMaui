using System;
using System.Globalization;
using JoshWellControl.Models;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Converters;

public sealed class SectionLengthConverter : IValueConverter
{
	public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
	{
		if (value is Models.Models.AnnulusSection s)
			return (s.ToMD_m - s.FromMD_m).ToString("F2");
		return "";
	}

	public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
		=> throw new NotImplementedException();
}