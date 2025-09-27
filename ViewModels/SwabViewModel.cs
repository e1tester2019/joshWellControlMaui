using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;
using JoshWellControl.Services;

namespace JoshWellControl.ViewModels;

public sealed partial class SwabViewModel : StateBackedViewModel
{
    // ---- Bindable inputs ----
    [ObservableProperty] private double mudDensity_kgpm3;

    // UI is m/min (service converts to m/s internally)
    [ObservableProperty] private double hoistSpeed_mpermin;

    [ObservableProperty] private double startMD_m = 3000;
    [ObservableProperty] private double endMD_m = 0;

    [ObservableProperty] private double eccentricityFactor;
    [ObservableProperty] private double sabpSafetyFactor;

    // Preferred Fann readings
    [ObservableProperty] private double? theta600;
    [ObservableProperty] private double? theta300;

    // Manual PL fallback
    [ObservableProperty] private double pL_K_Pa_s_n;
    [ObservableProperty] private double pL_n;

    // Manual Bingham fallback (report units)
    // YP [Pa], PV [mPa·s]
    [ObservableProperty] private double bG_YieldStress_Pa;
    [ObservableProperty] private double bG_PlasticVisc_mPa_s;

    // ---- Output ----
    [ObservableProperty] private double recommendedSABP_kPa;

    // Model selection
    [ObservableProperty] private SwabModelType selectedModel = SwabModelType.PowerLawApprox;

    public IList<SwabModelType> Models { get; } =
        Enum.GetValues(typeof(SwabModelType)).Cast<SwabModelType>().ToList();

    // Visibility helpers
    public bool HasFann =>
        Theta600.HasValue && Theta300.HasValue &&
        Theta600.Value > Theta300.Value && Theta300.Value > 0;

    public bool ShowPLManual =>
        SelectedModel == SwabModelType.PowerLawApprox && !HasFann;

    public bool ShowBinghamManual =>
        (SelectedModel == SwabModelType.SimpleBingham ||
         SelectedModel == SwabModelType.PowerLawLowShearMatched) && !HasFann;

    partial void OnSelectedModelChanged(SwabModelType value)
    {
        OnPropertyChanged(nameof(ShowPLManual));
        OnPropertyChanged(nameof(ShowBinghamManual));
    }
    partial void OnTheta600Changed(double? value)
    {
        OnPropertyChanged(nameof(HasFann));
        OnPropertyChanged(nameof(ShowPLManual));
        OnPropertyChanged(nameof(ShowBinghamManual));
    }
    partial void OnTheta300Changed(double? value)
    {
        OnPropertyChanged(nameof(HasFann));
        OnPropertyChanged(nameof(ShowPLManual));
        OnPropertyChanged(nameof(ShowBinghamManual));
    }

    private readonly ISwabEstimatorService _svc;
    private IGeometryService _geo;
    private readonly ITrajectoryService _traj;
    private readonly ProjectState _state;
    private readonly DefaultsService _defaults;

    public SwabViewModel(ISwabEstimatorService svc, ITrajectoryService traj, ProjectState state, DefaultsService storage)
        : base(state, storage)
    {
        _svc = svc;
        _traj = traj;
        _state = state;
        _defaults = storage;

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

    public override void LoadFromState()
    {
        _geo = new GeometryService(_state.DrillString, _state.Annulus);
        MudDensity_kgpm3 = _state.Settings.BaseMudDensity_kgpm3;
        HoistSpeed_mpermin = _state.Swab.HoistSpeed_mps;
        StartMD_m = _state.DrillString.Max(s => s.FromMD_m);
        EndMD_m = 0;
        EccentricityFactor = 1;
        SabpSafetyFactor = 1.1;
        Theta600 = 84;
        Theta300 = 48;
    }

    public override void FlushToState()
    {
        _state.Settings.BaseMudDensity_kgpm3 = MudDensity_kgpm3;
        _state.Swab.HoistSpeed_mps = HoistSpeed_mpermin;
        _state.Swab.EccentricityFactor = EccentricityFactor;
        _state.Swab.SabpSafetyFactor = SabpSafetyFactor;
        _state.Swab.Theta600 = Theta600;
        _state.Swab.Theta300 = Theta300;
        Save();
    }

    [RelayCommand]
    private void Defaults()
    {
        MudDensity_kgpm3 = _state.Settings.BaseMudDensity_kgpm3 > 0
            ? _state.Settings.BaseMudDensity_kgpm3
            : 1080;

        HoistSpeed_mpermin = 10.0;      // UI in m/min
        EccentricityFactor = 1.00;      // start with neutral; bump later if desired
        SabpSafetyFactor = 1.10;

        // Preferred rheology: clear to encourage Fann entry, keep sensible fallbacks
        Theta600 = null; Theta300 = null;

        PL_K_Pa_s_n = 0.25;
        PL_n = 0.60;

        BG_YieldStress_Pa = 8.0;        // Pa
        BG_PlasticVisc_mPa_s = 20.0;    // mPa·s

        if (_state.Surveys.Count > 0)
        {
            StartMD_m = _state.Surveys.Max(s => s.Md_m);
            EndMD_m = _state.Surveys.Min(s => s.Md_m);
        }
    }

    [RelayCommand]
    private void Estimate()
    {
        // Trajectory sampler
        var results = _traj.Compute(_state.Surveys);
        var tvdOfMd = _traj.BuildTvdOfMd(results);
        var sampler = new LambdaTvd(tvdOfMd);

        _geo = new GeometryService(_state.DrillString, _state.Annulus);

        // Build input for the estimator (service expects m/min, PV mPa·s, YP Pa, 600/300 if present)
        var input = new SwabInputService
        {
            Rho_kgpm3 = MudDensity_kgpm3,
            HoistSpeed_mpermin = HoistSpeed_mpermin,   // <-- m/min (service converts)
            StartMD_m = StartMD_m,
            EndMD_m = EndMD_m,
            Step_m = Math.Max(0.5, _state.Settings.Step_m > 0 ? _state.Settings.Step_m : 2.0),
            EccentricityFactor = EccentricityFactor,
            SabpSafetyFactor = SabpSafetyFactor,

            Model = SelectedModel,

            // Preferred: Fann 600/300
            Theta600 = Theta600,
            Theta300 = Theta300,

            // Fallbacks if Fann missing
            PL_K_Pa_s_n = PL_K_Pa_s_n,
            PL_n = PL_n,
            BG_YieldStress_Pa = BG_YieldStress_Pa,
            BG_PlasticVisc_mPa_s = BG_PlasticVisc_mPa_s
        };

        var estimate = _svc.Estimate(input, _geo, sampler);
        RecommendedSABP_kPa = estimate.RecommendedSABP_kPa;

        // Persist for other pages (if you use it elsewhere)
        _state.Settings.InitialSABP_kPa = RecommendedSABP_kPa;
    }
}