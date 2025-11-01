using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;
using JoshWellControl.Services;


namespace JoshWellControl.ViewModels
{
    public sealed partial class EcdMudCapViewModel : StateBackedViewModel
    {
        [ObservableProperty] private ObservableCollection<TripStep> steps = new();
        [ObservableProperty] private ObservableCollection<TripStepRowVM> debugSteps = new();
        [ObservableProperty] private bool canRun = true;
        [ObservableProperty] private string validationMessage = "";
        private readonly INumericalTripModelService _engine;
        private readonly TrajectoryService _trajectory;
        
        public EcdMudCapViewModel(INumericalTripModelService engine, ProjectState state, TrajectoryService trajectory,
            DefaultsService storage) : base(state, storage)
        {
            _engine = engine;
            _trajectory = trajectory;
            LoadFromState();
        }
        public override void LoadFromState()
        {
            
        }
        public override void FlushToState()
        {
            
        }

        private void Validate()
        {
            var inputs = BuildInputs();
            if (inputs is null)
            {
                CanRun = false;
                ValidationMessage = "Invalid inputs";
                return;
            }
            CanRun = true;
            ValidationMessage = "Validation passed. But you have not implemented it yet...";
        }

        private TripInputs BuildInputs() => new TripInputs
        {
            Surveys = State.Surveys,
            DrillString = State.DrillString,
            Annulus = State.Annulus,
            Slug = State.Slug,
            Backfill = State.Backfill,
            Settings = State.Settings,
            Window = State.Window,
            HoleBottomMD_m = State.DrillString.Max(x => x.ToMD_m),
        };

        [RelayCommand(CanExecute = nameof(CanRun))]
        private void Run()
        {
            Log("Run() — starting ECDMudCapModelService.Run()");
            
            var surveys = State.Surveys;
            _trajectory.SetSurveys(surveys);
            var geom = new GeometryService(State.DrillString, State.Annulus); // fresh snapshot
            
            Steps.Clear();

            var results = _engine.RunMudCap( new NumericalTripModelService.TripInput
            {
                TvdOfMd = md => _trajectory.TvdOfMd(md),
                ShoeTvd_m = _trajectory.TvdFromMd(State.DrillString.Max(x => x.ToMD_m)),
                StartBitMD_m = State.Settings.StartMD_m,
                EndMD_m = State.Settings.EndMD_m,
                Step_m = State.Settings.Step_m,
                BaseMudDensity_kgpm3 = State.Settings.BaseMudDensity_kgpm3,
                SlugDensity_kgpm3 = 1800,
                SlugPlaceAtMD_m = 221,
                SlugTotalVolume_m3 = 1.8,
                BackfillDensity_kgpm3 = 1250,
                FixedBackfillVolume_m3 = 14.54,
                SwitchToBaseAfterFixed = false,
                TargetESDAtBit_kgpm3 = 1320,
                InitialSABP_kPa = 0,
                PipeDisplacement_m3 = (from,to) => PipeDispFromSections(State.DrillString, from, to),
                CrackFloatPressure_kPa = 2100,
                UseParcelEqualizationAtStart = true,
                EnableParcelDebug = true,
            }, geom);
            
            Steps = new ObservableCollection<TripStep>(results);
            Log($"Run() — produced {results.Count} steps.");
            if (results.Count > 0)
            {
                var last = results[^1];
                Log($"Run() — end: BitTVD={last.BitTVD_m:F0} m, SABP={last.SABP_kPa:F0} kPa, ESD@TD={last.ESDatTD_kgpm3:F1} kg/m³, ESD@Bit={last.ESDatBit_kgpm3:F1} kg/m³");
            }

            // Build once, off-UI (or on UI, but in memory first)
            var vmList = new List<TripStepRowVM>(results.Count);

            for (int i = 0; i < results.Count; i++)
            {
                try
                {
                    var vm = new TripStepRowVM(results[i])
                    {
                        IsMudCap = true
                    };
                    vmList.Add(vm);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"VM build failed at index {i}: {ex}");
                    throw; // keep this during debugging so you see the real stack
                }
            }

            // Now assign to the property the CollectionView binds to
            DebugSteps = new ObservableCollection<TripStepRowVM>(vmList);
            OnPropertyChanged(nameof(DebugSteps));
        }
        private static double PipeDispFromSections(
            IReadOnlyList<JoshWellControl.Models.DrillStringSection> sections,
            double fromMD, double toMD)
        {
            if (toMD < fromMD) (fromMD, toMD) = (toMD, fromMD);

            double total_m3 = 0.0;
            foreach (var s in sections)
            {
                // overlap of [fromMD,toMD] with this section
                double a = Math.Max(fromMD, s.FromMD_m);
                double b = Math.Min(toMD, s.ToMD_m);
                if (b <= a) continue;

                double od_m = (s.Tubular?.OuterDiameter_mm ?? 0) / 1000.0;
                double id_m = (s.Tubular?.InnerDiameter_mm ?? 0) / 1000.0;
                double area_m2 = Math.PI * 0.25 * (od_m * od_m - id_m * id_m);
                total_m3 += area_m2 * (b - a);
            }

            return total_m3;
        }
    }
}