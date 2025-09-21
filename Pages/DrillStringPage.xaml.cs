using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Pages;

public partial class DrillStringPage : ContentPage
{
	public DrillStringPage()
	{
		InitializeComponent();
	}
	
	public DrillStringPage(AllViewModels.DrillStringViewModel vm)
	{
		InitializeComponent();
		BindingContext = vm;
	}
}