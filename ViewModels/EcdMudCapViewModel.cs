using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using JoshWellControl.Drawing;
using JoshWellControl.Models;
using JoshWellControl.Services;

namespace JoshWellControl.ViewModels
{
    public sealed class EcdMudCapViewModel : StateBackedViewModel
    {
        private readonly IEcdMudCapCalculatorService _calc;
        private readonly IGeometryService _geom;
        private readonly ITrajectoryService _traj;

        // If your ProjectState exposes a TVD sampler/delegate, we’ll use it; otherwise fallback to TVD=MD.
        private Func<double, double> _tvdOfMd = md => md;

        // ---------- Observable properties ----------
        public EcdMudCapInput Input { get; } = new();

        private string _status = "Ready.";
        public string Status
        {
            get => _status;
            set => SetProperty(ref _status, value);
        }

        public ObservableCollection<EcdMudCapStep> Steps { get; } = new();

        // Exposed for the GraphicsView binding in XAML
        public EcdMudCapDrawable Drawable { get; }

        // ---------- Commands ----------
        public IRelayCommand DesignCommand { get; }
        public IRelayCommand RunCommand { get; }
        public IRelayCommand ClearCommand { get; }
        public IRelayCommand ExportCsvCommand { get; }
        

        // ---------- Ctor (DI) ----------
        public EcdMudCapViewModel(
            ProjectState state,
            IEcdMudCapCalculatorService calc,
            DefaultsService? storage = null,
            ITrajectoryService? traj = null)
            : base(state, storage)
        {
            _calc = calc;
            _geom = new GeometryService(state.DrillString, state.Annulus);
            _traj = traj;

            // Drawable pulls latest step state via this accessor
            Drawable = new EcdMudCapDrawable(() => Steps);

            // Commands
            DesignCommand = new RelayCommand(OnDesign);
            RunCommand    = new RelayCommand(OnRun);
            ClearCommand  = new RelayCommand(OnClear);
            ExportCsvCommand = new RelayCommand(OnExportCsv);
            
            // in EcdMudCapViewModel ctor, after Steps is created
            Steps.CollectionChanged += (_, __) => InvalidateGraphic();
        }

        // ---------- Lifecycle ----------
        public override void Activate()
        {
            base.Activate();

            // Try to acquire a TVD-of-MD delegate from ProjectState if available
            // (replace these checks with your actual state plumbing)
            _tvdOfMd = md => _traj.TvdOfMd(md);  

            // Populate UI fields from state if you persist them
            LoadFromState();
        }

        public override void Deactivate()
        {
            // Persist current UI values back to state
            FlushToState();
            Save();
            base.Deactivate();
        }

        // ---------- State sync ----------
        public override void LoadFromState()
        {
            var s = State?.EcdMudCap;
            if (s == null) return;

            Input.TargetESD_kgpm3        = s.TargetESD_kgpm3;
            Input.BaseMudDensity_kgpm3   = s.BaseMudDensity_kgpm3;
            Input.SlugDensity_kgpm3      = s.SlugDensity_kgpm3;
            Input.BalancingDensity_kgpm3 = s.BalancingDensity_kgpm3;
            Input.DryPipeDensity_kgpm3   = s.DryPipeDensity_kgpm3;

            Input.ControlTVD_m           = s.ControlTVD_m;
            Input.FinalSlugTopTVD_m      = s.FinalSlugTopTVD_m;
            Input.Step_m                 = s.Step_m;
            Input.StartBitMD_m           = s.StartBitMD_m;
            Input.EndBitMD_m             = s.EndBitMD_m;

            Input.SlugInitialTopTVD_m    = s.SlugInitialTopTVD_m;
            Input.SlugVolume_m3          = s.SlugVolume_m3;
            Input.BalancingVolume_m3     = s.BalancingVolume_m3;
            Input.DryPipeVolume_m3       = s.DryPipeVolume_m3;

            Status = "Loaded ECD Mud Cap parameters from state.";
        }

        public override void FlushToState()
        {
            var s = State.EcdMudCap ??= new EcdMudCapState();

            s.TargetESD_kgpm3        = Input.TargetESD_kgpm3;
            s.BaseMudDensity_kgpm3   = Input.BaseMudDensity_kgpm3;
            s.SlugDensity_kgpm3      = Input.SlugDensity_kgpm3;
            s.BalancingDensity_kgpm3 = Input.BalancingDensity_kgpm3;
            s.DryPipeDensity_kgpm3   = Input.DryPipeDensity_kgpm3;

            s.ControlTVD_m           = Input.ControlTVD_m;
            s.FinalSlugTopTVD_m      = Input.FinalSlugTopTVD_m;
            s.Step_m                 = Input.Step_m;
            s.StartBitMD_m           = Input.StartBitMD_m;
            s.EndBitMD_m             = Input.EndBitMD_m;

            s.SlugInitialTopTVD_m    = Input.SlugInitialTopTVD_m;
            s.SlugVolume_m3          = Input.SlugVolume_m3;
            s.BalancingVolume_m3     = Input.BalancingVolume_m3;
            s.DryPipeVolume_m3       = Input.DryPipeVolume_m3;
        }

        // ---------- Command handlers ----------
        private void OnDesign()
        {
            try
            {
                _calc.Design(Input, _geom, _tvdOfMd);
                Status = $"Designed: Vs≈{Input.SlugVolume_m3:F2} m³, Vb≈{Input.BalancingVolume_m3:F2} m³, " +
                         $"Vd≈{Input.DryPipeVolume_m3:F2} m³, initialTop≈{Input.SlugInitialTopTVD_m:F0} m TVD";
                FlushToState(); Save();
            }
            catch (Exception ex)
            {
                Status = "Design failed: " + ex.Message;
            }
        }

        private void OnRun()
        {
            try
            {
                Steps.Clear();
                var list = _calc.Run(Input, _geom, _tvdOfMd);
                foreach (var s in list) Steps.Add(s);
                Status = $"Sim complete: {Steps.Count} steps.";
                InvalidateGraphic();
                FlushToState(); Save();
            }
            catch (Exception ex)
            {
                Status = "Run failed: " + ex.Message;
            }
        }

        private void OnClear()
        {
            Steps.Clear();
            Status = "Cleared.";
            InvalidateGraphic();
        }

        private void OnExportCsv()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("BitMD,BitTVD,ESD@Control,ESD@Bit,SABP,Ann_dP,Pok_dP");
                foreach (var s in Steps)
                    sb.AppendLine($"{s.BitMD_m:F1},{s.BitTVD_m:F1},{s.ESDatControl_kgpm3:F1},{s.ESDatBit_kgpm3:F1},{s.SABP_kPa:F0},{s.AnnulusDeltaP_kPa:F0},{s.PocketDeltaP_kPa:F0}");

                var path = Path.Combine(FileSystem.CacheDirectory, $"EcdMudCap_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
                File.WriteAllText(path, sb.ToString());
                Status = $"Exported: {path}";
            }
            catch (Exception ex)
            {
                Status = "Export failed: " + ex.Message;
            }
        }

        // ---------- Helpers ----------
        private void InvalidateGraphic()
        {
            // GraphicsView will redraw when bound data changes; if you have a message bus for invalidate, fire it here.
            // Bus.Send(new RedrawRequestMessage()); // example if you use messages
        }

        private static Func<double, double>? TryGetTvdOfMdFromState(ProjectState state)
        {
            // Adapt this to your actual state/surveys.
            // Example patterns:
            // return state.Trajectory?.GetTvdOfMdDelegate();
            // or:
            // return md => state.SurveySampler.TvdAt(md);
            return null;
        }

        // Utility: raise property changed
        private bool SetProperty<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null)
        {
            if (Equals(storage, value)) return false;
            storage = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => base.OnPropertyChanged(new PropertyChangedEventArgs(name));
    }
}