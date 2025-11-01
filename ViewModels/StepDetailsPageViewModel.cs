using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using JoshWellControl.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Controls;

namespace JoshWellControl.ViewModels;

public sealed partial class StepDetailsViewModel : ObservableObject
{
	public string Header { get; }
	public bool IsMudCap { get; set; }
	
	[ObservableProperty] private TripStep step = new();
	
	
	public double FixedTdTvd_m { get; set; }
	
	public ICommand CloseCommand { get; }

	[RelayCommand]
	private void NextStep()
	{
		var vM = Application.Current.MainPage.Handler.MauiContext.Services.GetRequiredService<EcdMudCapViewModel>();
		if (vM == null) return;
		var index = vM.Steps.IndexOf(Step);
		if (index != null && index < vM.Steps.Count - 1)
		{
			Step = vM.Steps[index + 1];
		}
	}
	
	[RelayCommand]
	private void PreviousStep()
	{
		var vM = Application.Current.MainPage.Handler.MauiContext.Services.GetRequiredService<EcdMudCapViewModel>();
		if (vM == null) return;
		var index = vM.Steps.IndexOf(Step);
		if (index != null && index > 0)
		{
			Step = vM.Steps[index - 1];
		}
	}

	public StepDetailsViewModel(TripStep step, bool isMudCap)
	{
		Step = step;
		IsMudCap = isMudCap;
		Header = $"MD {step.BitMD_m:F1}  |  TVD {step.BitTVD_m:F1}";
		CloseCommand = new Command(async () => await Application.Current.MainPage.Navigation.PopModalAsync());
	}

	partial void OnStepChanged(TripStep? value)
	{
		FixedTdTvd_m = Step.BottomTVD_m;
		RefreshDiagram();
	}

	public void RefreshDiagram()
	{
		WeakReferenceMessenger.Default.Send(
			new DiagramRefreshMessage((Step, FixedTdTvd_m))
		);
	}
}

public sealed class DiagramRefreshMessage((TripStep?, double?) value)
	: ValueChangedMessage<(TripStep? Step, double? FixedTdTvd_m)>(value);