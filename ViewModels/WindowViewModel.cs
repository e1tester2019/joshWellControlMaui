using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CoreGraphics;
using JoshWellControl.Models;

namespace JoshWellControl.ViewModels;

public sealed partial class WindowViewModel : ObservableObject
	{
		[ObservableProperty] private GradientPoint pore = new();
		[ObservableProperty] private GradientPoint frac = new();
		
		// [ObservableProperty] private GradientPoint? selectedPore;
		// [ObservableProperty] private GradientPoint? selectedFrac;

		// [RelayCommand]
		// private void ImportPoreCsv()
		// {
		// }
		//
		// [RelayCommand]
		// private void ImportFracCsv()
		// {
		// }

		public WindowViewModel(ProjectState? state = null)
		{
			if (state != null)
			{
				// bind directly to shared state so simulation/instructions see updates
				Pore = state.Window.Pore;
				Frac = state.Window.Frac;
			}

			// // Seed one point if empty (optional)
			// if (Pore.Count == 0) Pore.Add(new GradientPoint { TVD_m = 0, Gradient_kgpm3perm = 1020 });
			// if (Frac.Count == 0) Frac.Add(new GradientPoint { TVD_m = 0, Gradient_kgpm3perm = 1600 });
		}

		[RelayCommand]
		public void Apply()
		{
			
		}

		[RelayCommand]
		public void Defaults()
		{
			
		}

		// // ---- Pore commands ----
		// [RelayCommand]
		// private void AddPore()
		// {
		// 	double tvd = Pore.Count > 0 ? Pore[^1].TVD_m + 100 : 0;
		// 	Pore.Add(new GradientPoint { TVD_m = tvd, Gradient_kgpm3perm = Pore[^1].Gradient_kgpm3perm });
		// }
		//
		// [RelayCommand]
		// private void DeleteSelectedPore()
		// {
		// 	if (SelectedPore is null) return;
		// 	Pore.Remove(SelectedPore);
		// 	SelectedPore = null;
		// }
		//
		// [RelayCommand]
		// private void MovePoreUp(GradientPoint? gp)
		// {
		// 	if (gp is null) return;
		// 	int i = Pore.IndexOf(gp);
		// 	if (i > 0) Pore.Move(i, i - 1);
		// }
		//
		// [RelayCommand]
		// private void MovePoreDown(GradientPoint? gp)
		// {
		// 	if (gp is null) return;
		// 	int i = Pore.IndexOf(gp);
		// 	if (i >= 0 && i < Pore.Count - 1) Pore.Move(i, i + 1);
		// }
		//
		// [RelayCommand]
		// private void SortPore()
		// {
		// 	var sorted = Pore.OrderBy(p => p.TVD_m).ToList();
		// 	Pore.Clear();
		// 	foreach (var p in sorted) Pore.Add(p);
		// }
		//
		// [RelayCommand]
		// private void NormalizePore()
		// {
		// 	SortPore();
		// 	// clamp duplicates to +0.1 m to keep strictly increasing
		// 	for (int i = 1; i < Pore.Count; i++)
		// 		if (Pore[i].TVD_m <= Pore[i - 1].TVD_m)
		// 			Pore[i].TVD_m = Pore[i - 1].TVD_m + 0.1;
		// 	OnPropertyChanged(nameof(Pore));
		// }
		//
		// // ---- Frac commands ----
		// [RelayCommand]
		// private void AddFrac()
		// {
		// 	double tvd = Frac.Count > 0 ? Frac[^1].TVD_m + 100 : 0;
		// 	Frac.Add(new GradientPoint { TVD_m = tvd, Gradient_kgpm3perm = Frac[^1].Gradient_kgpm3perm });
		// }
		//
		// [RelayCommand]
		// private void DeleteSelectedFrac()
		// {
		// 	if (SelectedFrac is null) return;
		// 	Frac.Remove(SelectedFrac);
		// 	SelectedFrac = null;
		// }
		//
		// [RelayCommand]
		// private void MoveFracUp(GradientPoint? gp)
		// {
		// 	if (gp is null) return;
		// 	int i = Frac.IndexOf(gp);
		// 	if (i > 0) Frac.Move(i, i - 1);
		// }
		//
		// [RelayCommand]
		// private void MoveFracDown(GradientPoint? gp)
		// {
		// 	if (gp is null) return;
		// 	int i = Frac.IndexOf(gp);
		// 	if (i >= 0 && i < Frac.Count - 1) Frac.Move(i, i + 1);
		// }
		//
		// [RelayCommand]
		// private void SortFrac()
		// {
		// 	var sorted = Frac.OrderBy(p => p.TVD_m).ToList();
		// 	Frac.Clear();
		// 	foreach (var p in sorted) Frac.Add(p);
		// }
		//
		// [RelayCommand]
		// private void NormalizeFrac()
		// {
		// 	SortFrac();
		// 	for (int i = 1; i < Frac.Count; i++)
		// 		if (Frac[i].TVD_m <= Frac[i - 1].TVD_m)
		// 			Frac[i].TVD_m = Frac[i - 1].TVD_m + 0.1;
		// 	OnPropertyChanged(nameof(Frac));
		// }
	}