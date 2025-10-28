using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;
using JoshWellControl.Services;

#nullable enable

// ---------- UI-friendly KV row for "Explain math" ----------
public sealed record ExplainRow(string Key, string Val);

// ---------- Draft VM shown in each step card ----------
public partial class StepDraftVM : ObservableObject
{
    // Inputs (editable)
    [ObservableProperty] private double pull_m;                 // planned pull
    [ObservableProperty] private double? fill_m3;               // user top fill (m3); null => auto use recommendation
    [ObservableProperty] private double? fillRho_kgpm3;         // density for fill (kg/m3); null => use active
    [ObservableProperty] private double hoistSpeed_mpm;         // for swab
    [ObservableProperty] private double? overrideSABP_kPa;      // optional override

    // Outputs (read-only)
    [ObservableProperty] private bool willCrack;
    [ObservableProperty] private double predictedPitGain_m3;

    [ObservableProperty] private double wetBackfill_m3;
    [ObservableProperty] private double dryBackfill_m3;

    [ObservableProperty] private double minimumBackfill_m3;
    [ObservableProperty] private double recommendedBackfill_m3;
    [ObservableProperty] private double recommendedBackfillRho_kgpm3;

    [ObservableProperty] private double sABP_Static_kPa;
    [ObservableProperty] private double sABP_Dynamic_kPa;
    [ObservableProperty] private double swab_kPa;

    [ObservableProperty] private double eSD_TD_AfterFill_kgpm3;

    [ObservableProperty] private bool isLocked;
    [ObservableProperty] private int? commitIndex;
    

    public ObservableCollection<ExplainRow> ExplainRows { get; } = new();

    // Helper to translate to engine request
    public StepRequest ToRequest()
        => new(
            Pull_m: Math.Max(0, Pull_m),
            TopFill_m3: Fill_m3,
            TopFillRho_kgpm3: FillRho_kgpm3,
            TargetSABP_kPa: OverrideSABP_kPa,
            HoistSpeed_mpm: Math.Max(0, HoistSpeed_mpm)
        );
}

// ---------- Commit VM (history row) ----------
public sealed class CommitVM
{
    public int Index { get; }
    public double OldBitMD_m { get; }
    public double NewBitMD_m { get; }
    public bool FloatClosedAfter { get; }
    public double SABP_kPa { get; }
    public double ESD_TD_kgpm3 { get; }
    public double ActualTopFill_m3 { get; }
    public double ActualTopFillRho_kgpm3 { get; }
    public double PitGainFromPulse_m3 { get; }
    public double Tanks_m3 { get; }

    public CommitVM(CommitRow row)
    {
        Index = row.Index;
        OldBitMD_m = row.OldBitMD_m;
        NewBitMD_m = row.NewBitMD_m;
        FloatClosedAfter = row.FloatClosedAfter;
        SABP_kPa = row.SABP_kPa;
        ESD_TD_kgpm3 = row.ESD_TD_kgpm3;
        ActualTopFill_m3 = row.ActualTopFill_m3;
        ActualTopFillRho_kgpm3 = row.ActualTopFillRho_kgpm3;
        PitGainFromPulse_m3 = row.PitGainFromPulse_m3;
        Tanks_m3 = row.Tanks_m3;
    }
}

// ---------- Page ViewModel ----------
public partial class TripStepBuilderViewModel : ObservableObject
{
    private readonly IRealTimeTripEngine2 _engine;

    // Header-ish values (bind as needed)
    [ObservableProperty] private double bitMD_m;
    [ObservableProperty] private double esdTD_kgpm3;
    [ObservableProperty] private double sabp_kPa;
    [ObservableProperty] private bool floatClosed;
    

    // Useful default for new rows
    public double ActiveDensity_kgpm3 { get; }
    public double BackFillDensity_kgpm3 { get; }

    public ObservableCollection<StepDraftVM> Drafts { get; } = new();
    public ObservableCollection<CommitVM> Commits { get; } = new();

    public ICommand AddStepCommand { get; }
    public ICommand RecalculateCommand { get; }   // per-row, uses current inputs
    public ICommand CommitCommand { get; }
    public ICommand SuggestCommand { get; }

public TripStepBuilderViewModel(
    IRealTimeTripEngine2 engine,
    ProjectState state,
    TrajectoryService trajectory,
    DefaultsService storage)
{
    _engine = engine;

    ActiveDensity_kgpm3 = state.Settings.BaseMudDensity_kgpm3;
    BackFillDensity_kgpm3 = state.Backfill.BackfillDensity_kgpm3;

    // Build trajectory + geometry
    trajectory.SetSurveys(state.Surveys);
    var geom = new GeometryService(state.DrillString, state.Annulus);
    Func<double,double> tvdOfMd = md => trajectory.TvdFromMd(md);

    // Pull inputs from state
    double bitMD              = state.Settings.StartMD_m;
    double tdTvd_m            = tvdOfMd(state.DrillString.Max(x => x.ToMD_m));
    double shoeTvd_m          = tdTvd_m; // or your shoe depth TVD if different
    double baseRho            = state.Settings.BaseMudDensity_kgpm3;
    double slugRho            = state.Slug.Density_kgpm3;
    double slugTopMD          = state.Slug.PlaceAtMD_m;
    double slugTotalVol       = state.Slug.TotalVolume_m3;
    double crack_kPa          = state.Settings.CrackFloatsPressure_kPa;
    double initialSabp_kPa    = state.Settings.InitialSABP_kPa;
    double targetESD_TD       = state.Settings.PorePressurePlusOverKill_kgpm3;
    double parcelVol_m3       = 0.1;

    var input = new NumericalTripModelService.TripInput
    {
        TvdOfMd                     = tvdOfMd,
        ShoeTvd_m                   = shoeTvd_m,
        StartBitMD_m                = bitMD,
        EndMD_m                     = 0,                          // or your planned end MD
        CrackFloatPressure_kPa      = crack_kPa,
        BaseMudDensity_kgpm3        = baseRho,
        SlugDensity_kgpm3           = slugRho,
        SlugPlaceAtMD_m             = slugTopMD,
        SlugTotalVolume_m3          = slugTotalVol,
        BackfillDensity_kgpm3       = baseRho,
        FixedBackfillVolume_m3      = 0,
        SwitchToBaseAfterFixed      = true,
        TargetESDAtBit_kgpm3        = targetESD_TD,
        InitialSABP_kPa             = initialSabp_kPa,
        HoldSABPOpen                = false,
        ParcelVolume_m3             = parcelVol_m3,
        UseParcelEqualizationAtStart= true,
        UseSlugPulse                = true
    };

    // 🔐 Seed engine + satisfy EnsureReady()
    _engine.Initialize(input, geom);
    _engine.BindToSimulation(input, Array.Empty<TripStep>(), geom);

    AddStepCommand        = new RelayCommand(AddStep);
    RecalculateCommand    = new RelayCommand<StepDraftVM>(Recalculate);
    CommitCommand         = new RelayCommand<StepDraftVM>(Commit);
    SuggestCommand        = new RelayCommand<StepDraftVM>(Suggest);
    // now it's safe to read status / build UI
    RefreshHeader();
    AddStep();                // your normal flow
}
    // Add step
    private void AddStep()
    {
        var s = _engine.GetStatus();
        var draft = new StepDraftVM
        {
            Pull_m = 100,                  // default
            HoistSpeed_mpm = 10,
            FillRho_kgpm3 = BackFillDensity_kgpm3
        };

        draft.IsLocked = false;
        draft.CommitIndex = null;

        // auto-plan immediately
        var plan = _engine.PlanStep(draft.ToRequest());
        ApplyPlanToDraft(draft, plan);

        Drafts.Add(draft);
    }

    // Recalculate/Preview with current inputs of a row
    private void Recalculate(StepDraftVM? draft)
    {
        if (draft is null) return;
        var plan = _engine.PlanStep(draft.ToRequest());
        ApplyPlanToDraft(draft, plan);
    }

    private void Suggest(StepDraftVM? draft)
    {
        Recalculate(draft);
    }

    // Commit current row
    private void Commit(StepDraftVM? draft)
    {
        if (draft is null) return;

        // Re-plan for coherence and safety checks
        var plan = _engine.PlanStep(draft.ToRequest());

        // If user under-filled, nudge to minimum
        if (draft.Fill_m3.HasValue && draft.Fill_m3.Value + 1e-9 < plan.MinimumBackfill_m3)
        {
            // Bring draft up to minimum and re-plan once
            draft.Fill_m3 = plan.MinimumBackfill_m3;
            plan = _engine.PlanStep(draft.ToRequest());
            ApplyPlanToDraft(draft, plan);
        }

        var row  = _engine.CommitStep(draft.ToRequest(), plan);
        Commits.Add(new CommitVM(row));

        // Mark this draft as committed but keep it in the list as read-only history
        draft.IsLocked = true;
        draft.CommitIndex = row.Index;

        // Freeze user-editable inputs on the committed draft
        // (optional: reflect the actual committed fill and SABP)
        draft.Fill_m3 = row.ActualTopFill_m3;
        draft.FillRho_kgpm3 = row.ActualTopFillRho_kgpm3;
        draft.OverrideSABP_kPa = row.SABP_kPa;

        RefreshHeader();

        // Add a fresh, editable row after commit so the list "grows"
        AddStep();
    }

    // Push plan values into the draft (respect user overrides)
    private void ApplyPlanToDraft(StepDraftVM draft, StepPlan plan)
    {
        if (draft.IsLocked)
            return;

        draft.WetBackfill_m3  = plan.WetBackfill_m3;
        draft.DryBackfill_m3  = plan.DryBackfill_m3;

        draft.WillCrack = plan.WillCrack;
        draft.PredictedPitGain_m3 = plan.PredictedPitGain_m3;

        draft.MinimumBackfill_m3 = plan.MinimumBackfill_m3;
        draft.RecommendedBackfill_m3 = plan.RecommendedBackfill_m3;
        draft.RecommendedBackfillRho_kgpm3 = plan.RecommendedBackfillRho_kgpm3;

        draft.SABP_Static_kPa  = plan.SABP_Static_kPa;
        draft.SABP_Dynamic_kPa = plan.SABP_Dynamic_kPa;
        draft.Swab_kPa = plan.Swab_kPa;

        draft.ESD_TD_AfterFill_kgpm3 = plan.ESD_TD_AfterFill_kgpm3;

        // Prime user fields only if empty
        if (!draft.Fill_m3.HasValue)
            draft.Fill_m3 = plan.RecommendedBackfill_m3;
        if (!draft.FillRho_kgpm3.HasValue)
            draft.FillRho_kgpm3 = plan.RecommendedBackfillRho_kgpm3;
        if (!draft.OverrideSABP_kPa.HasValue)
            draft.OverrideSABP_kPa = plan.SABP_Static_kPa;

        // Explain
        draft.ExplainRows.Clear();
        foreach (var (k,v) in plan.Explain)
            draft.ExplainRows.Add(new ExplainRow(k,v));
    }

    private void RefreshHeader()
    {
        var s = _engine.GetStatus();

        // Core well state from engine
        BitMD_m     = s.BitMD_m;
        //BitTVD_m    = s.BitTVD_m;
        EsdTD_kgpm3 = s.ESD_TD_kgpm3;
        Sabp_kPa    = s.SABP_kPa;
        FloatClosed = s.FloatClosed;

        // Convert ESD to BHP using TD TVD (fallback to bit TVD if TD not set yet)
        //var tdTvd = TdTVD_m > 1e-6 ? TdTVD_m : BitTVD_m;

        //TargetBHP = TargetESDTD_kgpm3 * 0.00981 * tdTvd;
        //ActualBHP = EsdTD_kgpm3       * 0.00981 * tdTvd;

        //Overbalance = EsdTD_kgpm3 - TargetESDTD_kgpm3; // kg/m³
        //DeltaBHP    = ActualBHP    - TargetBHP;        // kPa

        // OnPropertyChanged(nameof(TargetBHP));
        // OnPropertyChanged(nameof(ActualBHP));
        // OnPropertyChanged(nameof(Overbalance));
        // OnPropertyChanged(nameof(DeltaBHP));
    }
}