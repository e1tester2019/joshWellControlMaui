using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using JoshWellControl.Models;

namespace JoshWellControl.ViewModels;

public partial class ECDStepsRowVM : ObservableObject
{
	[ObservableProperty] private string header;
	[ObservableProperty] private EcdMudCapStep step = new();
	[ObservableProperty] private double fixedTdTvd_m;

	public ECDStepsRowVM(EcdMudCapStep step)
	{
		Step = step;
	}
	
	
	[RelayCommand]
	private async Task Close()
	{
		await Application.Current.MainPage.Navigation.PopModalAsync();
	}
	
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

	partial void OnStepChanged(EcdMudCapStep? value)
	{
		FixedTdTvd_m = value?.BottomTVD_m ?? 0;
		Header = $"MD {Step.BitMD_m:F1}  |  TVD {Step.BitTVD_m:F1}";
		RefreshDiagram();
	}
	
	public void RefreshDiagram()
	{
		WeakReferenceMessenger.Default.Send(
			new DiagramRefreshMessageECD((Step, FixedTdTvd_m))
		);
	}
}

public sealed class DiagramRefreshMessageECD((EcdMudCapStep?, double?) value)
	: ValueChangedMessage<(EcdMudCapStep? Step, double? FixedTdTvd_m)>(value);