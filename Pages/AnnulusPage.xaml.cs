using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Pages;

public partial class AnnulusPage : ContentPage
{
	public AnnulusPage()
	{
		InitializeComponent();
	}
	public AnnulusPage(AllViewModels.AnnulusViewModel vm)
	{
		InitializeComponent();
		BindingContext = vm;
	}
}