using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;

namespace JoshWellControl.ViewModels;

public sealed partial class TripPlanViewModel : ObservableObject
	{
		// UI-bound fields
		[ObservableProperty] private double baseMudDensity_kgpm3;
		[ObservableProperty] private double crackFloatsPressure_kPa;
		[ObservableProperty] private double desiredOverKillDensity_kgpm3;
		[ObservableProperty] private double porePressurePlusOverKillDensity_kgpm3;

		[ObservableProperty] private double slugDensity_kgpm3;
		[ObservableProperty] private double slugVolume_m3;
		[ObservableProperty] private double slugPlaceAtMD_m;
		[ObservableProperty] private double slugPlaceAtTVD_m;
		[ObservableProperty] private double killWellPressure_kPa;
		[ObservableProperty] private double killAnnularPressure_kPa;
		[ObservableProperty] private double killPipePressure_kPa;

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
			CrackFloatsPressure_kPa = _state.Settings.CrackFloatsPressure_kPa;
			DesiredOverKillDensity_kgpm3 = _state.Settings.DesiredOverKillDensity_kgpm3;
			PorePressurePlusOverKillDensity_kgpm3 = _state.Settings.PorePressurePlusOverKill_kgpm3;

			SlugDensity_kgpm3 = _state.Slug.Density_kgpm3;
			SlugVolume_m3 = _state.Slug.TotalVolume_m3;
			SlugPlaceAtMD_m = _state.Slug.PlaceAtMD_m;
			SlugPlaceAtTVD_m = _state.Slug.PlaceAtTVD_m;
			KillWellPressure_kPa = _state.Slug.KillWellPressure_kPa;
			KillAnnularPressure_kPa = _state.Slug.KillAnnularPressure_kPa;
			KillPipePressure_kPa = _state.Slug.KillPipePressure_kPa;
			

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
			 _state.Settings.CrackFloatsPressure_kPa = CrackFloatsPressure_kPa;
			 _state.Settings.DesiredOverKillDensity_kgpm3 = DesiredOverKillDensity_kgpm3;
			 _state.Settings.PorePressurePlusOverKill_kgpm3 = PorePressurePlusOverKillDensity_kgpm3;

			 _state.Slug.Density_kgpm3 = SlugDensity_kgpm3;
			 _state.Slug.TotalVolume_m3 = SlugVolume_m3;
			 _state.Slug.PlaceAtMD_m = SlugPlaceAtMD_m;
			 _state.Slug.PlaceAtTVD_m = SlugPlaceAtTVD_m;
			 _state.Slug.KillWellPressure_kPa = KillWellPressure_kPa;
			 _state.Slug.KillAnnularPressure_kPa = KillAnnularPressure_kPa;
			 _state.Slug.KillPipePressure_kPa = KillPipePressure_kPa;
			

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