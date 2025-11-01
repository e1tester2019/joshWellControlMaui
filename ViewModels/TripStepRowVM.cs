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
	public TripStep Model { get; set; }
	public bool IsMudCap { get; set; } = false;

	public double BitMD_m                => Model.BitMD_m;
	public double BitTVD_m               => Model.BitTVD_m;
	public double ESDatBit_kgpm3         => Model.ESDatBit_kgpm3;
	public double ESDatShoe_kgpm3        => Model.ESDatShoe_kgpm3;
	public double ESDatBottom_kgpm3      => Model.ESDatBottom_kgpm3;
	public double SABP_kPa               => Model.SABP_kPa;
	public double SlugBottomMD_m         => Model.SlugBottomMD_m;
	public double BackfillRemaining_m3   => Model.BackfillRemaining_m3;
	
	public double SwabDropToBit_kPa => Model.SwabDropToBit_kPa;
	public double SABP_Dynamic_kPa => Model.SABP_Dynamic_kPa;
	

	public IReadOnlyList<DebugKV> Details => Model.Details ?? [];
	public IReadOnlyList<LayerRow> Layers => Model.Layers ?? [];
	
	
	bool _isExpanded;
	public bool IsExpanded
	{
		get => _isExpanded;
		set { if (_isExpanded != value) { _isExpanded = value; OnPropertyChanged(); } }
	}

	public ICommand ToggleExpandCommand { get; }
	public ICommand ShowDetailsCommand { get; set; }

	public TripStepRowVM(TripStep model)
	{
		Model = model;
		IsExpanded = false;
		ToggleExpandCommand = new Command(() => IsExpanded = !IsExpanded);

		ShowDetailsCommand = new Command(async (obj) =>
		{
			var vm = new StepDetailsViewModel(Model, IsMudCap);
			await Application.Current.MainPage.Navigation.PushModalAsync(new StepDetailsPage { BindingContext = vm }); 
		});
	}

	public event PropertyChangedEventHandler? PropertyChanged;
	void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? n = null)
		=> PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}