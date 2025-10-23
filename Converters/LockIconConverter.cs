using System;
using System.Globalization;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Converters
{
	public sealed class LockIconConverter : IValueConverter
	{
		// Converts bool → icon string
		public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
		{
			bool isLocked = value is bool b && b;
			return isLocked ? "🔒" : "🔓";  // show opposite intent: if locked, pressing will unlock
		}

		// Converts back if you ever bind TwoWay (not needed here)
		public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
			throw new NotImplementedException();
	}
}