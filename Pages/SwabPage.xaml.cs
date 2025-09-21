using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Pages;

public partial class SwabPage : ContentPage
{
	public SwabPage()
	{
		InitializeComponent();
	}
	
	public SwabPage(AllViewModels.SwabViewModel vm)
	{
		InitializeComponent();
		BindingContext = vm;
	}
}