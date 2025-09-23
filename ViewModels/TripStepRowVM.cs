using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Input;
using JoshWellControl.Models;
using JoshWellControl.Pages;
using Microsoft.Maui.Controls;

namespace JoshWellControl.ViewModels;

public sealed class TripStepRowVM : INotifyPropertyChanged
{
	public TripStep Model { get; }

	public double BitMD_m                => Model.BitMD_m;
	public double BitTVD_m               => Model.BitTVD_m;
	public double ESDatBit_kgpm3         => Model.ESDatBit_kgpm3;
	public double ESDatShoe_kgpm3        => Model.ESDatShoe_kgpm3;
	public double ESDatBottom_kgpm3      => Model.ESDatBottom_kgpm3;
	public double SABP_kPa               => Model.SABP_kPa;
	public double SlugBottomMD_m         => Model.SlugBottomMD_m;
	public double BackfillRemaining_m3   => Model.BackfillRemaining_m3;

	public IReadOnlyList<DebugKV> Details => Model.Details ?? [];
	public IReadOnlyList<LayerRow> Layers => Model.Layers ?? [];
	
	public IReadOnlyList<LayerRow> LayersPocket { get; }
	public IReadOnlyList<LayerRow> LayersAnnulus { get; }
	public IReadOnlyList<LayerRow> LayersString { get; }
	
	// Totals for each section (example: pocket)
	public LayerTotals TotalsPocket { get; private set; }
	public LayerTotals TotalsAnnulus { get; private set; }
	public LayerTotals TotalsString { get; private set; }

	bool _isExpanded;
	public bool IsExpanded
	{
		get => _isExpanded;
		set { if (_isExpanded != value) { _isExpanded = value; OnPropertyChanged(); } }
	}
	
	static LayerTotals Sum(IEnumerable<LayerRow> rows)
	{
		if (rows == null)
		{
			new LayerTotals(0, 0, 0, 0, 0);
		}
		double tvd = 0, vol = 0, mass = 0, hp = 0;
		foreach (var r in rows)
		{
			if (r == null) continue;
			tvd  += Math.Max(0, r.BottomTVD - r.TopTVD);
			r.DetaHydroStaticPressure_kPa = tvd * r.Rho_kgpm3 * 0.00981;
			vol  += r.Volume_m3;
			mass += r.Rho_kgpm3 * r.Volume_m3 / 1_000.0; // kg/m³ * m³
			hp   += r.DetaHydroStaticPressure_kPa; // if you prefer, sum per-layer Δp instead of endpoints
		}
		return new LayerTotals(rows.Count(), tvd, vol, mass, hp);
	}
	
	public sealed record LayerTotals(int Count, double TVD_m, double Volume_m3, double Mass_kg, double DeltaP_kPa);

	public ICommand ToggleExpandCommand { get; }
	public ICommand ShowDetailsCommand { get; set; }

	public TripStepRowVM(TripStep model)
	{
		Model = model;
		IsExpanded = false;
		ToggleExpandCommand = new Command(() => IsExpanded = !IsExpanded);

		ShowDetailsCommand = new Command(async (obj) =>
		{
			var vm = new StepDetailsViewModel(Model);
			await Application.Current.MainPage.Navigation.PushModalAsync(new StepDetailsPage { BindingContext = vm }); 
		});
		
		// Always materialize to concrete lists so bindings never hit lazy enumerables
		var all = (model.Layers ?? []).ToList();

		LayersPocket  = all.Where(r => r.Side == "Pocket").ToList();
		LayersAnnulus = all.Where(r => r.Side == "Annulus").ToList();
		LayersString  = all.Where(r => r.Side == "String").ToList();

		TotalsPocket  = Sum(LayersPocket);
		TotalsAnnulus = Sum(LayersAnnulus);
		TotalsString  = Sum(LayersString);
	}

	public event PropertyChangedEventHandler? PropertyChanged;
	void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? n = null)
		=> PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}