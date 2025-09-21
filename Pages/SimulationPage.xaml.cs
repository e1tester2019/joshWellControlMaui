using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Pages;

public partial class SimulationPage : ContentPage
{
	public SimulationPage()
	{
		InitializeComponent();
	}
	
	public SimulationPage(SimulationViewModel vm)
	{
		InitializeComponent();
		BindingContext = vm;
	}

	protected override void OnAppearing()
	{
		base.OnAppearing();
		// Optional: run validation on appear
		(BindingContext as SimulationViewModel)?.ValidateCommand.Execute(null);
	}
}