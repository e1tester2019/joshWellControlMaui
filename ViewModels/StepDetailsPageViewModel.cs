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
	public IReadOnlyList<DebugKV> Details { get; }
	public IReadOnlyList<LayerRow> LayersPocket { get; }
	public TripStepRowVM.LayerTotals TotalsPocket { get; }

	public ICommand CloseCommand { get; }

	public StepDetailsViewModel(TripStep step)
	{
		Header = $"MD {step.BitMD_m:F1}  |  TVD {step.BitTVD_m:F1}";
		// Snapshots so UI can’t change underfoot
		Details      = (step.Details ?? []).ToList();
		LayersPocket = (step.Layers?.Where(l => l.Side == "Pocket") ?? []).ToList();
		TotalsPocket = ComputeTotals(LayersPocket);
		CloseCommand = new Command(async () => await Application.Current.MainPage.Navigation.PopModalAsync());
	}

	private static TripStepRowVM.LayerTotals ComputeTotals(IEnumerable<LayerRow> rows)
	{
		double tvd = 0, dp = 0;
		foreach (var r in rows)
		{
			tvd += Math.Max(0, r.BottomTVD - r.TopTVD);
			dp  += r.DetaHydroStaticPressure_kPa;
		}
		return new TripStepRowVM.LayerTotals(rows.Count(), tvd, 0, 0, dp);
	}
}