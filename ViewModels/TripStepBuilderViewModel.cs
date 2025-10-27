using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Services;
using JoshWellControl.Models;

public partial class TripStepBuilderViewModel : ObservableObject
{
	private readonly IRealTimeTripEngine _engine;
	private int _nextIndex = 1;

	public ObservableCollection<TripStepDraft> Drafts { get; } = new();

	// ——— Page-level status (current engine state) ———
	[ObservableProperty] private double wellMD_m;
	[ObservableProperty] private double bitMD_m;
	[ObservableProperty] private double tdTVD_m;
	[ObservableProperty] private double bitTVD_m;
	[ObservableProperty] private double esdTD_kgpm3;
	[ObservableProperty] private double targetESDTD_kgpm3;
	[ObservableProperty] private double sabp_kPa;
	[ObservableProperty] private bool floatClosed;
	[ObservableProperty] private string floatIntent = "-";
	[ObservableProperty] private bool isInitialSettingsVisible = true;
	[ObservableProperty] private double overbalance;
	[ObservableProperty] private double actualBHP;

	// ——— Initial Settings form fields (UI bindings) ———
	[ObservableProperty] private double startDepth_m;
	[ObservableProperty] private double slugVolume_m3;
	[ObservableProperty] private double slugDensity_kgpm3;
	[ObservableProperty] private double activeDensity_kgpm3;
	[ObservableProperty] private double theta600;
	[ObservableProperty] private double theta300;
	[ObservableProperty] private double tripSpeed_mpm;
	[ObservableProperty] private double overkill_kgpm3;
	[ObservableProperty] private double crackFloatPressure_kPa;
	[ObservableProperty] private double backfillDensity_kgpm3;
	[ObservableProperty] private double slugPitGain_m3;
	[ObservableProperty] private double initialSabp_kPa;
	[ObservableProperty] private double targetBHP;
	[ObservableProperty] private double deltaBHP;

// TripStepBuilderViewModel.cs (constructor)
	public TripStepBuilderViewModel(
		IRealTimeTripEngine engine,
		ProjectState state,
		TrajectoryService trajectory,
		DefaultsService storage)
	{
		_engine = engine;

		// Build trajectory + geometry from current project
		trajectory.SetSurveys(state.Surveys);
		var geom = new GeometryService(state.DrillString, state.Annulus);
		Func<double, double> tvdOfMd = md => trajectory.TvdFromMd(md);

		// Pull inputs from your State
		double wellMD = state.DrillString.Max(x => x.FromMD_m);
		double bitMD = state.Settings.StartMD_m; // starting bit MD for this live section
		double bitTVD = tvdOfMd(bitMD);
		double shoeTvd_m = tvdOfMd(state.DrillString.Max(x => x.ToMD_m));
		double tdTVD_m = tvdOfMd(state.DrillString.Max(x => x.ToMD_m));
		double baseRho_kgpm3 = state.Settings.BaseMudDensity_kgpm3;
		double slugRho_kgpm3 = state.Slug.Density_kgpm3;
		double slugTopMD_m = state.Slug.PlaceAtMD_m;
		double slugTotalVolume_m3 = state.Slug.TotalVolume_m3;
		double crack_kPa = state.Settings.CrackFloatsPressure_kPa;
		double reseat_kPa = crack_kPa * 0.1;
		double targetESD_TD_kgpm3 = state.Settings.PorePressurePlusOverKill_kgpm3;
		double initialSABP_kPa = state.Settings.InitialSABP_kPa;
		double parcelVol_m3 = 0.1; // 100 L parcels
		double targetBHP = targetESD_TD_kgpm3 * 0.00981 * tdTVD_m;

		// Initialize initial-settings properties for bindings
		WellMD_m = wellMD;
		StartDepth_m = bitMD;
		TdTVD_m = tdTVD_m;
		BitTVD_m = bitTVD;
		SlugVolume_m3 = slugTotalVolume_m3;
		SlugDensity_kgpm3 = slugRho_kgpm3;
		ActiveDensity_kgpm3 = baseRho_kgpm3;
		// Rheology defaults if available elsewhere can be set here
		Theta600 = state.Swab.Theta600 ?? 0.0;
		Theta300 = state.Swab.Theta300 ?? 0.0;
		TripSpeed_mpm = state.Swab.HoistSpeed_mps * 60.0;
		TargetESDTD_kgpm3 = targetESD_TD_kgpm3;
		CrackFloatPressure_kPa = crack_kPa;
		BackfillDensity_kgpm3 = baseRho_kgpm3;
		InitialSabp_kPa = initialSABP_kPa;
		
		TargetBHP = targetBHP;
		// After engine init we can estimate slug pit gain

		// 🔐 Initialize REALTIME engine (must be before any GetStatus/preview)
		_engine.Initialize(
			tvdOfMd: tvdOfMd,
			geom: geom,
			bitMD: bitMD,
			shoeTvd_m: shoeTvd_m,
			baseRho_kgpm3: baseRho_kgpm3,
			slugRho_kgpm3: slugRho_kgpm3,
			slugTopMD_m: slugTopMD_m,
			slugTotalVolume_m3: slugTotalVolume_m3,
			crack_kPa: crack_kPa,
			reseat_kPa: reseat_kPa,
			targetESD_TD_kgpm3: targetESD_TD_kgpm3,
			initialSABP_kPa: initialSABP_kPa,
			parcelVol_m3: parcelVol_m3
		);

		// Now that engine is ready, we can populate any derived display values
		var status = _engine.GetStatus();
		SlugPitGain_m3 = status.ExpectedPitGainIfOpen_m3;
		Overbalance = -1;
		ActualBHP = -1;
		Overkill_kgpm3 = -1;
		DeltaBHP = ActualBHP - TargetBHP;
		Sabp_kPa = status.SABP_kPa;
		FloatClosed = status.FloatClosed;
		
		// …then build the first draft row, compute suggestions, and only then call RefreshStatus()
		AddStep();
		Suggest(Drafts[0]);
		RefreshHeader();
	}

	private void RefreshHeader()
	{
		var s = _engine.GetStatus();
		BitMD_m = s.BitMD_m;
		EsdTD_kgpm3 = s.ESD_TD_kgpm3;
		Sabp_kPa = s.SABP_kPa;
		FloatClosed = s.FloatClosed;
		FloatIntent = s.FloatClosed ? "Closed" : (s.DP_Bit_kPa >= s.Crack_kPa - 1 ? "Open" : "Near-crack");
	}

	// ---------- Commands ----------

	[RelayCommand]
	private void ToggleInitialSettings()
	{
		IsInitialSettingsVisible = !IsInitialSettingsVisible;
	}
	
	[RelayCommand]
	private void AddStep()
	{
		var s = _engine.GetStatus();
		var draft = new TripStepDraft
		{
			Index = Drafts.Count + 1,
			HoldSABP_kPa = s.SABP_kPa,
			Pull_m = 90,
			IsLocked = false
			// TopFill_* left null so SuggestForRow can populate smart defaults once
		};

		Drafts.Add(draft);
		SuggestForRow(draft);   // populate defaults once
	}

	[RelayCommand]
	private void DeleteStep(TripStepDraft row)
	{
		if (row is null || row.IsLocked && row.Index == 1) return;
		Drafts.Remove(row);
		Drafts[^1].IsLocked = false;
		RefreshHeader();
	}

	[RelayCommand]
	private void Suggest(TripStepDraft row)
	{
		if (row is null) return;
		SuggestForRow(row);
	}

	private void SuggestForRow(TripStepDraft row)
	{
		var s = _engine.GetStatus();
		var geom = (_engine as RealTimeTripEngine)!.Geometry;

		// --- 1) Clean pull length & boundaries
		double dL = row.Pull_m;
		if (dL <= 0) dL = 90; // sensible default
		if (dL > s.BitMD_m) dL = s.BitMD_m; // don’t pull above surface
		double mdTop = Math.Max(0.0, s.BitMD_m - dL);
		double mdBot = s.BitMD_m;

		// --- 2) Phase-correct base fill
		double baseFill_m3 = s.FloatClosed
			? geom.VolumeOfStringOD_m3(mdTop, mdBot)        // wet pull: OD displacement
			: geom.SteelArea_m2(mdBot) * dL;                // dry pull: steel displacement

		// --- 3) Should we subtract a likely pit gain?
		// Only if float is open NOW or near-crack on this step.
		bool nearCrack = !s.FloatClosed && (s.DP_Bit_kPa >= s.Crack_kPa - 200.0);
		double expectedPitGain = ( !s.FloatClosed || nearCrack ) ? s.ExpectedPitGainIfOpen_m3 : 0.0;

		// Clamp subtraction to never exceed the dry-pull replacement
		double dryReplacement_m3 = geom.SteelArea_m2(mdBot) * dL;
		double subtractPit = Math.Min(expectedPitGain, dryReplacement_m3);

		// Final suggested backfill for this step
		double recoFill_m3 = Math.Max(0.0, baseFill_m3 - subtractPit);

		// --- 4) Suggest density (active mud), unless you want kill by policy
		double recoRho = (_engine as RealTimeTripEngine)!.InferBaseRho();

		// --- 5) Save suggestions
		row.Suggest_Pull_m = dL;
		row.Suggest_SABP_kPa = s.SABP_kPa;
		row.Suggest_TopFill_m3 = recoFill_m3;
		row.Suggest_TopFillRho_kgpm3 = recoRho;

		// --- 6) Only pre-fill editable fields if user hasn’t entered them yet
		if (row.Pull_m <= 0) row.Pull_m = dL;
		if (row.TopFill_m3 is null) row.TopFill_m3 = recoFill_m3;
		if (row.TopFillRho_kgpm3 is null) row.TopFillRho_kgpm3 = recoRho;
		if (row.HoldSABP_kPa <= 0) row.HoldSABP_kPa = s.SABP_kPa;

		OnPropertyChanged(nameof(Drafts));
	}

	[RelayCommand]
	private void Preview(TripStepDraft row)
	{
		if (row is null) return;

		// Clone the engine and run a simulated single step (no mutation)
		var preview = (_engine as RealTimeTripEngine)!;
		var (pitGain, esdAfter) = preview.PredictOnePulsePitGainAndESD_ForDraft(
			pull_m: row.Pull_m,
			topFill_m3: row.TopFill_m3 ?? 0,
			topFillRho_kgpm3: row.TopFillRho_kgpm3 ?? 0,
			holdSABP_kPa: row.HoldSABP_kPa);

		var s = _engine.GetStatus();
		row.Prev_FloatClosed = s.FloatClosed;
		row.Prev_FloatIntent = s.FloatClosed ? "Closed" : (s.DP_Bit_kPa >= s.Crack_kPa - 1 ? "Open" : "Near-crack");
		row.Prev_ExpectedPitGain_m3 = pitGain;
		row.Prev_ESD_TD_kgpm3 = esdAfter;
		row.Prev_SABP_kPa = row.HoldSABP_kPa;
		row.Prev_BitMD_m = s.BitMD_m - row.Pull_m;

		OnPropertyChanged(nameof(Drafts));
	}

	[RelayCommand]
	private void Lock(TripStepDraft row)
	{
		if (row is null || row.IsLocked) return;

		var result = (_engine as RealTimeTripEngine)!.RunSingleStep(
			stepIndex: row.Index,
			pullLength_m: row.Pull_m,
			topFill_m3: row.TopFill_m3,
			topFillRho_kgpm3: row.TopFillRho_kgpm3,
			holdSABP_kPa: row.HoldSABP_kPa);

		row.IsLocked = true;
		row.Commit_PitGain_m3 = result.PitGainFromPulse_m3;
		row.Commit_Tanks_m3 = result.Tanks_m3;

		RefreshHeader();
		// Add a fresh, suggested row after lock
		AddStep();
		SuggestForRow(Drafts[^1]);
	}
}