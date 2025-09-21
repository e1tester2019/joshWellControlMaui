using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Pages;

public partial class InstructionsPage : ContentPage
{
	public InstructionsPage()
	{
		InitializeComponent();
	}
	
	public InstructionsPage(AllViewModels.InstructionsViewModel vm)
	{
		InitializeComponent();
		BindingContext = vm;
	}
}