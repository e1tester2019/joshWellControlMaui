using System;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;
using JoshWellControl.Services;
using SwabInput = JoshWellControl.Models.SwabInput;

namespace JoshWellControl.ViewModels;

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
			var input = new SwabInputService
			{
				Rho_kgpm3 = MudDensity_kgpm3,
				HoistSpeed_mps = HoistSpeed_mps,
				StartMD_m = StartMD_m,
				EndMD_m = EndMD_m,
				Step_m = Math.Max(0.5, _state.Settings.Step_m > 0 ? _state.Settings.Step_m : 2.0),
				EccentricityFactor = EccentricityFactor,
				SabpSafetyFactor = SabpSafetyFactor,
				Model = IsPowerLaw ? SwabModelType.PowerLawApprox : SwabModelType.SimpleBingham,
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