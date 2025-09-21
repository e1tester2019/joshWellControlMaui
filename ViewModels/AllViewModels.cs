using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;
using JoshWellControl.Services;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Storage;

namespace JoshWellControl.ViewModels;

public partial class AllViewModels
{
	public sealed partial class DrillStringViewModel : ObservableObject
	{
		[ObservableProperty] private ObservableCollection<Models.Models.DrillStringSection> sections = new();
		[ObservableProperty] private double totalLength_m;
		[ObservableProperty] private Models.Models.DrillStringSection? selected;
		
		private readonly ProjectState _state;

		public DrillStringViewModel(ProjectState state)
		{
			_state = state;
		}
		

		[RelayCommand]
		private void RemoveSection(Models.Models.DrillStringSection s)
		{
			Sections.Remove(s);
			RecalcTotal();
		}

		[RelayCommand]
		private async Task ImportCsv()
		{
			/* ... */
		}

		[RelayCommand]
		private async Task ExportCsv()
		{
			/* ... */
		}

		private void RecalcTotal() => TotalLength_m = Sections.Sum(s => s.ToMD_m - s.FromMD_m);

		[RelayCommand]
		private void AddSection()
		{
			double from = Sections.Count == 0 ? 0 : Sections[^1].ToMD_m;
			double to = from + 90; // default ~ one stand
			Sections.Add(new Models.Models.DrillStringSection
			{
				FromMD_m = from,
				ToMD_m = to,
				Tubular = new Models.Models.Tubular
					{ Name = "DP", OuterDiameter_mm = 127, InnerDiameter_mm = 108, Length_m = to - from }
			});
			Normalize();
		}

		[RelayCommand]
		private void DeleteSelected()
		{
			if (Selected is null) return;
			Sections.Remove(Selected);
			Selected = null;
		}

		[RelayCommand]
		private void DeleteRow(Models.Models.DrillStringSection? row)
		{
			if (row is null) return;
			Sections.Remove(row);
			if (ReferenceEquals(Selected, row)) Selected = null;
		}

		[RelayCommand]
		private void MoveUp(Models.Models.DrillStringSection? row)
		{
			if (row is null) return;
			int i = Sections.IndexOf(row);
			if (i > 0) Sections.Move(i, i - 1);
		}

		[RelayCommand]
		private void MoveDown(Models.Models.DrillStringSection? row)
		{
			if (row is null) return;
			int i = Sections.IndexOf(row);
			if (i >= 0 && i < Sections.Count - 1) Sections.Move(i, i + 1);
		}

		[RelayCommand]
		private void SortByFromMd()
		{
			var sorted = Sections.OrderBy(s => s.FromMD_m).ToList();
			Sections.Clear();
			foreach (var s in sorted) Sections.Add(s);
		}

		[RelayCommand]
		private void Normalize()
		{
			// ensure non-overlap, strictly increasing, and keep Length_m consistent with MDs
			SortByFromMd();
			for (int i = 0; i < Sections.Count; i++)
			{
				var s = Sections[i];
				if (s.ToMD_m <= s.FromMD_m)
					s.ToMD_m = s.FromMD_m + 1; // minimal positive
				s.Tubular.Length_m = s.ToMD_m - s.FromMD_m;

				// prevent overlap with next
				if (i < Sections.Count - 1 && Sections[i + 1].FromMD_m < s.ToMD_m)
					Sections[i + 1].FromMD_m = s.ToMD_m;
			}

			OnPropertyChanged(nameof(Sections));
		}
	}

	public sealed partial class AnnulusViewModel : ObservableObject
	{
		[ObservableProperty] private ObservableCollection<Models.Models.AnnulusSection> sections = new();
		[ObservableProperty] private Models.Models.AnnulusSection? selected;
		
		private readonly ProjectState _state;

		public AnnulusViewModel(ProjectState state)
		{
			_state = state;
		}

		[RelayCommand]
		private void AddSection()
		{
			double from = Sections.Count == 0 ? 0.0 : Sections[^1].ToMD_m;
			double to = from + 200.0; // default ~ one casing joint span, tweak as you like
			Sections.Add(new Models.Models.AnnulusSection
			{
				Name = "Open Hole",
				FromMD_m = from,
				ToMD_m = to,
				HoleOrCasingOD_mm = 216.0
			});
			Normalize();
		}

		[RelayCommand]
		private void DeleteSelected()
		{
			if (Selected is null) return;
			Sections.Remove(Selected);
			Selected = null;
		}

		[RelayCommand]
		private void DeleteRow(Models.Models.AnnulusSection? row)
		{
			if (row is null) return;
			Sections.Remove(row);
			if (ReferenceEquals(Selected, row)) Selected = null;
		}

		[RelayCommand]
		private void MoveUp(Models.Models.AnnulusSection? row)
		{
			if (row is null) return;
			int i = Sections.IndexOf(row);
			if (i > 0) Sections.Move(i, i - 1);
		}

		[RelayCommand]
		private void MoveDown(Models.Models.AnnulusSection? row)
		{
			if (row is null) return;
			int i = Sections.IndexOf(row);
			if (i >= 0 && i < Sections.Count - 1) Sections.Move(i, i + 1);
		}

		[RelayCommand]
		private void SortByFromMd()
		{
			var sorted = Sections.OrderBy(s => s.FromMD_m).ToList();
			Sections.Clear();
			foreach (var s in sorted) Sections.Add(s);
		}

		[RelayCommand]
		private void Normalize()
		{
			// Ensure strictly increasing, non-overlapping, and clamp lengths to >= minimal epsilon
			SortByFromMd();
			for (int i = 0; i < Sections.Count; i++)
			{
				var s = Sections[i];
				if (s.ToMD_m <= s.FromMD_m)
					s.ToMD_m = s.FromMD_m + 1.0;

				if (i < Sections.Count - 1 && Sections[i + 1].FromMD_m < s.ToMD_m)
					Sections[i + 1].FromMD_m = s.ToMD_m;
			}

			OnPropertyChanged(nameof(Sections));
		}
	}

	public sealed partial class WindowViewModel : ObservableObject
	{
		[ObservableProperty] private ObservableCollection<Models.Models.GradientPoint> pore = new();
		[ObservableProperty] private ObservableCollection<Models.Models.GradientPoint> frac = new();
		[ObservableProperty] private Models.Models.GradientPoint? selectedPore;
		[ObservableProperty] private Models.Models.GradientPoint? selectedFrac;

		[RelayCommand]
		private void ImportPoreCsv()
		{
		}

		[RelayCommand]
		private void ImportFracCsv()
		{
		}

		public WindowViewModel(ProjectState? state = null)
		{
			if (state != null)
			{
				// bind directly to shared state so simulation/instructions see updates
				Pore = state.Window.Pore;
				Frac = state.Window.Frac;
			}

			// Seed one point if empty (optional)
			if (Pore.Count == 0) Pore.Add(new Models.Models.GradientPoint { TVD_m = 0, Gradient_kgpm3perm = 1020 });
			if (Frac.Count == 0) Frac.Add(new Models.Models.GradientPoint { TVD_m = 0, Gradient_kgpm3perm = 1600 });
		}

		// ---- Pore commands ----
		[RelayCommand]
		private void AddPore()
		{
			double tvd = Pore.Count > 0 ? Pore[^1].TVD_m + 100 : 0;
			Pore.Add(new Models.Models.GradientPoint { TVD_m = tvd, Gradient_kgpm3perm = Pore[^1].Gradient_kgpm3perm });
		}

		[RelayCommand]
		private void DeleteSelectedPore()
		{
			if (SelectedPore is null) return;
			Pore.Remove(SelectedPore);
			SelectedPore = null;
		}

		[RelayCommand]
		private void MovePoreUp(Models.Models.GradientPoint? gp)
		{
			if (gp is null) return;
			int i = Pore.IndexOf(gp);
			if (i > 0) Pore.Move(i, i - 1);
		}

		[RelayCommand]
		private void MovePoreDown(Models.Models.GradientPoint? gp)
		{
			if (gp is null) return;
			int i = Pore.IndexOf(gp);
			if (i >= 0 && i < Pore.Count - 1) Pore.Move(i, i + 1);
		}

		[RelayCommand]
		private void SortPore()
		{
			var sorted = Pore.OrderBy(p => p.TVD_m).ToList();
			Pore.Clear();
			foreach (var p in sorted) Pore.Add(p);
		}

		[RelayCommand]
		private void NormalizePore()
		{
			SortPore();
			// clamp duplicates to +0.1 m to keep strictly increasing
			for (int i = 1; i < Pore.Count; i++)
				if (Pore[i].TVD_m <= Pore[i - 1].TVD_m)
					Pore[i].TVD_m = Pore[i - 1].TVD_m + 0.1;
			OnPropertyChanged(nameof(Pore));
		}

		// ---- Frac commands ----
		[RelayCommand]
		private void AddFrac()
		{
			double tvd = Frac.Count > 0 ? Frac[^1].TVD_m + 100 : 0;
			Frac.Add(new Models.Models.GradientPoint { TVD_m = tvd, Gradient_kgpm3perm = Frac[^1].Gradient_kgpm3perm });
		}

		[RelayCommand]
		private void DeleteSelectedFrac()
		{
			if (SelectedFrac is null) return;
			Frac.Remove(SelectedFrac);
			SelectedFrac = null;
		}

		[RelayCommand]
		private void MoveFracUp(Models.Models.GradientPoint? gp)
		{
			if (gp is null) return;
			int i = Frac.IndexOf(gp);
			if (i > 0) Frac.Move(i, i - 1);
		}

		[RelayCommand]
		private void MoveFracDown(Models.Models.GradientPoint? gp)
		{
			if (gp is null) return;
			int i = Frac.IndexOf(gp);
			if (i >= 0 && i < Frac.Count - 1) Frac.Move(i, i + 1);
		}

		[RelayCommand]
		private void SortFrac()
		{
			var sorted = Frac.OrderBy(p => p.TVD_m).ToList();
			Frac.Clear();
			foreach (var p in sorted) Frac.Add(p);
		}

		[RelayCommand]
		private void NormalizeFrac()
		{
			SortFrac();
			for (int i = 1; i < Frac.Count; i++)
				if (Frac[i].TVD_m <= Frac[i - 1].TVD_m)
					Frac[i].TVD_m = Frac[i - 1].TVD_m + 0.1;
			OnPropertyChanged(nameof(Frac));
		}
	}

	public sealed partial class TripPlanViewModel : ObservableObject
	{
		// UI-bound fields
		[ObservableProperty] private double baseMudDensity_kgpm3;

		[ObservableProperty] private double slugDensity_kgpm3;
		[ObservableProperty] private double slugVolume_m3;
		[ObservableProperty] private double slugPlaceAtMD_m;

		[ObservableProperty] private double backfillFixedVol_m3;
		[ObservableProperty] private double backfillDensity_kgpm3;
		[ObservableProperty] private bool switchToBaseAfterFixed = true;

		[ObservableProperty] private double startMD_m;
		[ObservableProperty] private double endMD_m;
		[ObservableProperty] private double step_m = 2.0;
		[ObservableProperty] private double initialSABP_kPa = 300;

		[ObservableProperty] private string status = "Edit values, then Apply.";

		private readonly ProjectState _state;

		public TripPlanViewModel(ProjectState state)
		{
			_state = state;
			// seed from state
			BaseMudDensity_kgpm3 = _state.Settings.BaseMudDensity_kgpm3;

			SlugDensity_kgpm3 = _state.Slug.Density_kgpm3;
			SlugVolume_m3 = _state.Slug.TotalVolume_m3;
			SlugPlaceAtMD_m = _state.Slug.PlaceAtMD_m;

			BackfillFixedVol_m3 = _state.Backfill.FixedVolume_m3;
			BackfillDensity_kgpm3 = _state.Backfill.BackfillDensity_kgpm3;
			SwitchToBaseAfterFixed = _state.Backfill.SwitchToBaseAfterFixed;

			StartMD_m = _state.Settings.StartMD_m;
			EndMD_m = _state.Settings.EndMD_m;
			Step_m = _state.Settings.Step_m;
			InitialSABP_kPa = _state.Settings.InitialSABP_kPa;

			UpdateStatus();
		}

		[RelayCommand]
		private void Apply()
		{
			// push values back into shared state
			_state.Settings.BaseMudDensity_kgpm3 = BaseMudDensity_kgpm3;

			_state.Slug.Density_kgpm3 = SlugDensity_kgpm3;
			_state.Slug.TotalVolume_m3 = SlugVolume_m3;
			_state.Slug.PlaceAtMD_m = SlugPlaceAtMD_m;

			_state.Backfill.FixedVolume_m3 = BackfillFixedVol_m3;
			_state.Backfill.BackfillDensity_kgpm3 = BackfillDensity_kgpm3;
			_state.Backfill.SwitchToBaseAfterFixed = SwitchToBaseAfterFixed;

			_state.Settings.StartMD_m = StartMD_m;
			_state.Settings.EndMD_m = EndMD_m;
			_state.Settings.Step_m = Step_m;
			_state.Settings.InitialSABP_kPa = InitialSABP_kPa;

			UpdateStatus("Applied.");
		}

		[RelayCommand]
		private void Defaults()
		{
			BaseMudDensity_kgpm3 = 1080;

			SlugDensity_kgpm3 = 1400;
			SlugVolume_m3 = 3.0;
			SlugPlaceAtMD_m = StartMD_m;

			BackfillFixedVol_m3 = 10.0;
			BackfillDensity_kgpm3 = 1300;
			SwitchToBaseAfterFixed = true;

			Step_m = 2.0;
			if (StartMD_m < EndMD_m) (StartMD_m, EndMD_m) = (EndMD_m, StartMD_m);
			InitialSABP_kPa = 300;

			UpdateStatus("Defaults loaded (remember to Apply).");
		}

		[RelayCommand]
		private void SwapStartEnd()
		{
			(StartMD_m, EndMD_m) = (EndMD_m, StartMD_m);
			UpdateStatus("Swapped start/end (remember to Apply).");
		}

		[RelayCommand]
		private void UseCurrentDepths()
		{
			// Simple helper: if Surveys exist, set StartMD to deepest survey MD, EndMD to shallowest
			if (_state.Surveys.Count > 0)
			{
				StartMD_m = _state.Surveys.Max(s => s.Md_m);
				EndMD_m = _state.Surveys.Min(s => s.Md_m);
				UpdateStatus("Depths loaded from Surveys (remember to Apply).");
			}
			else
			{
				UpdateStatus("No surveys found to infer depths.");
			}
		}

		private void UpdateStatus(string? msg = null)
		{
			Status = msg ??
			         $"Base ρ={BaseMudDensity_kgpm3:F0} | Slug ρ={SlugDensity_kgpm3:F0}, V={SlugVolume_m3:F2} | Backfill V={BackfillFixedVol_m3:F2}@{BackfillDensity_kgpm3:F0} | {StartMD_m:F1}→{EndMD_m:F1}, step {Step_m:F1}, SABP {InitialSABP_kPa:F0} kPa";
		}
	}

	public sealed partial class SwabViewModel : ObservableObject
	{
		// ---- Bindable inputs ----
		[ObservableProperty] private double mudDensity_kgpm3 = 1080;
		[ObservableProperty] private double hoistSpeed_mps = 0.2;
		[ObservableProperty] private double startMD_m = 3000;
		[ObservableProperty] private double endMD_m = 0;

		[ObservableProperty] private double eccentricityFactor = 0.3;
		[ObservableProperty] private double sabpSafetyFactor = 1.10;

		// Model selection
		[ObservableProperty] private int selectedModelIndex = 0; // 0 = PowerLaw, 1 = Bingham
		public bool IsPowerLaw => SelectedModelIndex == 0;
		public bool IsBingham => SelectedModelIndex == 1;

		// Power-Law
		[ObservableProperty] private double pL_K_Pa_s_n = 0.25;
		[ObservableProperty] private double pL_n = 0.6;

		// Bingham
		[ObservableProperty] private double bG_YieldStress_Pa = 8.0;
		[ObservableProperty] private double bG_PlasticVisc_Pa_s = 0.05;

		// ---- Output ----
		[ObservableProperty] private double recommendedSABP_kPa;

		private readonly ISwabEstimatorService _svc;
		private readonly IGeometryService _geo;
		private readonly ITrajectoryService _traj;
		private readonly ProjectState _state;

		public SwabViewModel(ISwabEstimatorService svc,
			IGeometryService geo,
			ITrajectoryService traj,
			ProjectState state)
		{
			_svc = svc;
			_geo = geo;
			_traj = traj;
			_state = state;

			// Seed from shared state where sensible
			MudDensity_kgpm3 = _state.Settings.BaseMudDensity_kgpm3 > 0
				? _state.Settings.BaseMudDensity_kgpm3
				: MudDensity_kgpm3;
			if (_state.Surveys.Count > 0)
			{
				StartMD_m = _state.Surveys.Max(s => s.Md_m);
				EndMD_m = _state.Surveys.Min(s => s.Md_m);
			}
		}

		partial void OnSelectedModelIndexChanged(int value)
		{
			OnPropertyChanged(nameof(IsPowerLaw));
			OnPropertyChanged(nameof(IsBingham));
		}

		[RelayCommand]
		private void Defaults()
		{
			MudDensity_kgpm3 = _state.Settings.BaseMudDensity_kgpm3 > 0 ? _state.Settings.BaseMudDensity_kgpm3 : 1080;
			HoistSpeed_mps = 0.2;
			EccentricityFactor = 0.3;
			SabpSafetyFactor = 1.10;
			SelectedModelIndex = 0;
			PL_K_Pa_s_n = 0.25;
			PL_n = 0.6;
			BG_YieldStress_Pa = 8.0;
			BG_PlasticVisc_Pa_s = 0.05;

			if (_state.Surveys.Count > 0)
			{
				StartMD_m = _state.Surveys.Max(s => s.Md_m);
				EndMD_m = _state.Surveys.Min(s => s.Md_m);
			}
		}

		[RelayCommand]
		private void Estimate()
		{
			// Build trajectory sampler
			var results = _traj.Compute(_state.Surveys);
			var tvdOfMd = _traj.BuildTvdOfMd(results);
			var sampler = new LambdaTvd(tvdOfMd);

			// Build SwabInput (your estimator contract)
			var input = new SwabInput
			{
				Rho_kgpm3 = MudDensity_kgpm3,
				HoistSpeed_mps = HoistSpeed_mps,
				StartMD_m = StartMD_m,
				EndMD_m = EndMD_m,
				Step_m = Math.Max(0.5, _state.Settings.Step_m > 0 ? _state.Settings.Step_m : 2.0),
				EccentricityFactor = EccentricityFactor,
				SabpSafetyFactor = SabpSafetyFactor,
				Model = IsPowerLaw ? RheologyModel.PowerLaw : RheologyModel.Bingham,
				PL_K_Pa_s_n = PL_K_Pa_s_n,
				PL_n = PL_n,
				BG_YieldStress_Pa = BG_YieldStress_Pa,
				BG_PlasticVisc_Pa_s = BG_PlasticVisc_Pa_s
			};

			var estimate = _svc.Estimate(input, _geo, sampler);
			RecommendedSABP_kPa = estimate.RecommendedSABP_kPa;

			// Optionally sync to ProjectState so other pages can use it
			_state.Settings.InitialSABP_kPa = RecommendedSABP_kPa;
		}
	}

	public sealed partial class InstructionsViewModel : ObservableObject
	{
		[ObservableProperty] private string instructionText = "";
		[ObservableProperty] private double standLength_m = 27.0;
		[ObservableProperty] private double? recommendedSABP_kPa;

		private readonly IInstructionBuilderService _svc;
		private readonly ProjectState _state;
		private readonly INumericalTripModelService _engine;

		public InstructionsViewModel(IInstructionBuilderService svc,
			ProjectState state,
			INumericalTripModelService engine)
		{
			_svc = svc;
			_state = state;
			_engine = engine;
		}

		// Build using whatever is currently in ProjectState (inputs) + a fresh run
		[RelayCommand]
		private void BuildFromState()
		{
			var inputs = new Models.Models.TripInputs
			{
				Surveys = _state.Surveys,
				DrillString = _state.DrillString,
				Annulus = _state.Annulus,
				Slug = _state.Slug,
				Backfill = _state.Backfill,
				Settings = _state.Settings
			};

			var (ok, msg) = _engine.ValidateInputs(inputs);
			if (!ok)
			{
				InstructionText = $"Validation failed: {msg}";
				return;
			}

			var steps = _engine.Run(inputs);
			InstructionText = _svc.Build(inputs, steps, _state.Window, StandLength_m, RecommendedSABP_kPa);
		}

		[RelayCommand]
		private async Task CopyToClipboard()
		{
			if (!string.IsNullOrWhiteSpace(InstructionText))
				await Clipboard.SetTextAsync(InstructionText);
		}

		[RelayCommand]
		private async Task SaveToFile()
		{
			// simple .txt export
			var fileName = $"TripInstructions_{DateTime.Now:yyyyMMdd_HHmm}.txt";
			var path = Path.Combine(FileSystem.CacheDirectory, fileName);
			File.WriteAllText(path, InstructionText ?? "");

			await Share.RequestAsync(new ShareFileRequest
			{
				Title = "Share Instructions",
				File = new ShareFile(path)
			});
		}
	}
}