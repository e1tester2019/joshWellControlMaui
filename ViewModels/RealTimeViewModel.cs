using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;
using JoshWellControl.Services;

namespace JoshWellControl.ViewModels;

public sealed partial class RealTimeViewModel : StateBackedViewModel
{
    private readonly IRealTimeTripEngine _engine;
    private readonly IGeometryService _geom;
    private readonly Func<double,double> _tvdOfMd;
    private readonly TrajectoryService _trajectory;

    // ----- Initial settings bound from the view (persisted in ProjectState) -----
    [ObservableProperty] private double startMD_m;                         // State.Settings.StartMD_m
    [ObservableProperty] private double baseMudDensity_kgpm3;              // State.Settings.BaseMudDensity_kgpm3
    [ObservableProperty] private double desiredOverKillDensity_kgpm3;      // State.Settings.DesiredOverKillDensity_kgpm3
    [ObservableProperty] private double initialSABP_kPa;                   // State.Settings.InitialSABP_kPa
    [ObservableProperty] private double crackFloatsPressure_kPa;           // State.Settings.CrackFloatsPressure_kPa
    [ObservableProperty] private double porePressurePlusOverKill_kgpm3;    // State.Settings.PorePressurePlusOverKill_kgpm3 (target ESD@TD)
    [ObservableProperty] private double userPitGainFromSlug_m3;            // State.Settings.UserPitGainFromSlug

    [ObservableProperty] private double backfillDensity_kgpm3;             // State.Backfill.BackfillDensity_kgpm3

    [ObservableProperty] private double slugTotalVolume_m3;                // State.Slug.TotalVolume_m3
    [ObservableProperty] private double slugDensity_kgpm3;                 // State.Slug.Density_kgpm3

    // ----- Action inputs bound from the view -----
    [ObservableProperty] private double bitMDInput_m;                      // for Hoist()
    [ObservableProperty] private double topFillVolInput_m3;
    [ObservableProperty] private double topFillRhoInput_kgpm3 = 1330;
    [ObservableProperty] private double sabpInput_kPa;                     // for ApplySABP()
    [ObservableProperty] private double tanksInput_m3;                     // for SetTanks()

    // ----- Readouts -----
    [ObservableProperty] private double bitMD_m;                           // live from engine
    [ObservableProperty] private double bitTVD_m;
    [ObservableProperty] private double sabp_kPa;                          // live from engine
    [ObservableProperty] private double pstrBit_kPa;
    [ObservableProperty] private double pannBit_kPa;
    [ObservableProperty] private double dpBit_kPa;
    [ObservableProperty] private bool   floatClosed;
    [ObservableProperty] private double esdTD_kgpm3;
    [ObservableProperty] private double expectedPitGain_m3;
    [ObservableProperty] private double expectedESDPostPulse_kgpm3;
    [ObservableProperty] private double lastPulsePitGain_m3;
    [ObservableProperty] private double cumulativePitGain_m3;
    [ObservableProperty] private double slugTopMD_m;
    [ObservableProperty] private double slugTopTVD_m;
    [ObservableProperty] private double slugBlockLen_m;
    [ObservableProperty] private double slugBlockVol_m3;
    [ObservableProperty] private double slugFrontToBit_m;
    [ObservableProperty] private double tanks_m3;

    // Layers for the reuse of your simulation visualization (adjust type if needed)
    public ObservableCollection<LayerRow> AnnulusLayers { get; } = new();
    public ObservableCollection<LayerRow> StringLayers  { get; } = new();
    
    public override void LoadFromState()
    {
        // Settings
        StartMD_m                      = State.Settings.StartMD_m;
        BaseMudDensity_kgpm3           = State.Settings.BaseMudDensity_kgpm3;
        DesiredOverKillDensity_kgpm3   = State.Settings.DesiredOverKillDensity_kgpm3;
        InitialSABP_kPa                = State.Settings.InitialSABP_kPa;
        CrackFloatsPressure_kPa        = State.Settings.CrackFloatsPressure_kPa;
        PorePressurePlusOverKill_kgpm3 = State.Settings.PorePressurePlusOverKill_kgpm3;
        UserPitGainFromSlug_m3         = State.Settings.UserPitGainFromSlug;

        // Backfill
        BackfillDensity_kgpm3          = State.Backfill.BackfillDensity_kgpm3;

        // Slug
        SlugTotalVolume_m3             = State.Slug.TotalVolume_m3;
        SlugDensity_kgpm3              = State.Slug.Density_kgpm3;

        // Also seed the action inputs with sensible defaults
        BitMDInput_m                   = StartMD_m;
        SabpInput_kPa                  = InitialSABP_kPa;
    }

    public override void FlushToState()
    {
        // Settings
        State.Settings.StartMD_m                    = StartMD_m;
        State.Settings.BaseMudDensity_kgpm3         = BaseMudDensity_kgpm3;
        State.Settings.DesiredOverKillDensity_kgpm3 = DesiredOverKillDensity_kgpm3;
        State.Settings.InitialSABP_kPa              = InitialSABP_kPa;
        State.Settings.CrackFloatsPressure_kPa      = CrackFloatsPressure_kPa;
        State.Settings.PorePressurePlusOverKill_kgpm3 = PorePressurePlusOverKill_kgpm3;
        State.Settings.UserPitGainFromSlug          = UserPitGainFromSlug_m3;

        // Backfill
        State.Backfill.BackfillDensity_kgpm3        = BackfillDensity_kgpm3;

        // Slug
        State.Slug.TotalVolume_m3                   = SlugTotalVolume_m3;
        State.Slug.Density_kgpm3                    = SlugDensity_kgpm3;

        Save();
    }

    public RealTimeViewModel(
        IRealTimeTripEngine engine,
        ProjectState state,
        TrajectoryService trajectory,
        DefaultsService storage) : base(state, storage)
    {
        _engine = engine;
        _trajectory = trajectory;

        LoadFromState(); // if you later store defaults here

        // Prepare geometry & trajectory from current project state
        _trajectory.SetSurveys(State.Surveys);
        _geom = new GeometryService(State.DrillString, State.Annulus);
        _tvdOfMd = md => _trajectory.TvdFromMd(md);

        // Pull inputs from State just like SimulationViewModel does
        double startBitMD_m      = State.Settings.StartMD_m;
        double shoeTvd_m         = _tvdOfMd(State.DrillString.Max(x => x.ToMD_m));
        double baseRho_kgpm3     = State.Settings.BaseMudDensity_kgpm3;
        double slugRho_kgpm3     = State.Slug.Density_kgpm3;
        double slugTopMD_m       = State.Slug.PlaceAtMD_m;
        double slugTotalVolume_m3= State.Slug.TotalVolume_m3;
        double crack_kPa         = State.Settings.CrackFloatsPressure_kPa;
        double reseat_kPa        = crack_kPa * 0.1;
        double targetESD_TD_kgpm3= State.Settings.PorePressurePlusOverKill_kgpm3;
        double initialSABP_kPa   = State.Settings.InitialSABP_kPa;
        double parcelVol_m3      = 0.1; // or expose in Settings later

        // Initialize the real-time engine
        _engine.Initialize(
            _tvdOfMd, _geom, startBitMD_m, shoeTvd_m,
            baseRho_kgpm3, slugRho_kgpm3, slugTopMD_m, slugTotalVolume_m3,
            crack_kPa, reseat_kPa, targetESD_TD_kgpm3, initialSABP_kPa,
            parcelVol_m3);

        // Seed UI inputs
        BitMDInput_m  = startBitMD_m;
        SabpInput_kPa = initialSABP_kPa;

        RefreshStatusAndLayers();
    }

    private void RefreshStatusAndLayers()
    {
        var s = _engine.GetStatus();

        BitTVD_m = s.BitTVD_m;
        PstrBit_kPa = s.PstrBit_kPa;
        PannBit_kPa = s.PannBit_kPa;
        DpBit_kPa = s.DP_Bit_kPa;
        FloatClosed = s.FloatClosed;
        EsdTD_kgpm3 = s.ESD_TD_kgpm3;
        ExpectedPitGain_m3 = s.ExpectedPitGainIfOpen_m3;
        ExpectedESDPostPulse_kgpm3 = s.ExpectedAnnulusESD_TD_kgpm3;
        LastPulsePitGain_m3 = s.LastPulsePitGain_m3;
        CumulativePitGain_m3 = s.CumulativePitGain_m3;
        SlugTopMD_m = s.SlugTopMD_m;
        SlugTopTVD_m = s.SlugTopTVD_m;
        SlugBlockLen_m = s.SlugBlockLen_m;
        SlugBlockVol_m3 = s.SlugBlockVol_m3;
        SlugFrontToBit_m = s.SlugFrontToBit_m;
        Tanks_m3 = s.Tanks_m3;

        // Optional: if your visual wants live layers, adapt here from engine stacks.
        // For now, just clear; you can map from engine stacks when you expose them.
        AnnulusLayers.Clear();
        StringLayers.Clear();
        // TODO: expose engine layer snapshots if you want to paint them here
    }

    [RelayCommand]
    private void Hoist()
    {
        _engine.OnHoistTo(BitMDInput_m);
        RefreshStatusAndLayers();
    }

    [RelayCommand]
    private void TopFill()
    {
        if (TopFillVolInput_m3 > 1e-6 && TopFillRhoInput_kgpm3 > 0)
        {
            _engine.OnTopFill(TopFillVolInput_m3, TopFillRhoInput_kgpm3);
            RefreshStatusAndLayers();
            TopFillVolInput_m3 = 0; // reset entry
        }
    }

    [RelayCommand]
    private void ApplySABP()
    {
        _engine.SetSABP(SabpInput_kPa);
        RefreshStatusAndLayers();
    }

    [RelayCommand]
    private void SetTanks()
    {
        _engine.SetTankVolume(TanksInput_m3);
        RefreshStatusAndLayers();
    }

    [RelayCommand]
    private void FirePulse()
    {
        _engine.FirePulseOnce();
        RefreshStatusAndLayers();
    }
}