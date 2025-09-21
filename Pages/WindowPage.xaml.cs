using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Pages;

public partial class WindowPage : ContentPage
{
	public WindowPage()
	{
		InitializeComponent();
	}
	
	public WindowPage(AllViewModels.WindowViewModel vm)
	{
		InitializeComponent();
		BindingContext = vm;
	}
}