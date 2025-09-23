using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using JoshWellControl.Models;
using Microsoft.Maui.Controls;

namespace JoshWellControl.ViewModels;

public sealed class StepDetailsViewModel
{
	public string Header { get; }
	
	public TripStep Step { get; }
	public ICommand CloseCommand { get; }

	public StepDetailsViewModel(TripStep step)
	{
		Step = step;
		Header = $"MD {step.BitMD_m:F1}  |  TVD {step.BitTVD_m:F1}";
		CloseCommand = new Command(async () => await Application.Current.MainPage.Navigation.PopModalAsync());
	}
	
}