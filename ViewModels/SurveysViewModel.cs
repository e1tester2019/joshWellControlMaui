using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;
using JoshWellControl.Services;
using Microsoft.Maui.ApplicationModel;

namespace JoshWellControl.ViewModels;

public sealed partial class SurveysViewModel : StateBackedViewModel
{
    [ObservableProperty] private ObservableCollection<SurveyStation> surveys = new();
    [ObservableProperty] private SurveyStation? selected;
    [ObservableProperty] private bool autoComputeTvd = true;
    [ObservableProperty] private bool isBusy;

    private readonly ITrajectoryService _traj;

    private CancellationTokenSource? _debounceCts;

    public SurveysViewModel(ITrajectoryService traj, ProjectState state, DefaultsService storage) : base(state, storage)
    {
        _traj = traj;
        LoadFromState();
        
        HookCollection(Surveys);

        if (Surveys.Count > 0)
            _ = RecomputeCoreAsync(force: true);
    }
    
    public override void LoadFromState()
    {
        Surveys = State.Surveys;
    }

    public override void FlushToState()
    {
        State.Surveys = Surveys;
        Save();
    }

    // ========= Collection change wiring =========
    private void HookCollection(ObservableCollection<SurveyStation> col)
    {
        col.CollectionChanged += OnSurveysCollectionChanged;
        foreach (var s in col) s.PropertyChanged += OnSurveyChanged;
    }
    private void UnhookCollection(ObservableCollection<SurveyStation> col)
    {
        col.CollectionChanged -= OnSurveysCollectionChanged;
        foreach (var s in col) s.PropertyChanged -= OnSurveyChanged;
    }
    private void OnSurveysCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
            foreach (SurveyStation s in e.OldItems) s.PropertyChanged -= OnSurveyChanged;
        if (e.NewItems != null)
            foreach (SurveyStation s in e.NewItems) s.PropertyChanged += OnSurveyChanged;

        DebouncedAutoRecompute();
    }
    private void OnSurveyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SurveyStation.Md_m)
                           or nameof(SurveyStation.Inc_deg)
                           or nameof(SurveyStation.Azi_deg))
            DebouncedAutoRecompute();
    }
    partial void OnAutoComputeTvdChanged(bool value)
    {
        if (value) DebouncedAutoRecompute();
    }
    private void DebouncedAutoRecompute()
    {
        if (!AutoComputeTvd) return;
        _debounceCts?.Cancel();
        _debounceCts = new CancellationTokenSource();
        var token = _debounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, token);
                if (!token.IsCancellationRequested)
                    await RecomputeCoreAsync(force: false);
            }
            catch (TaskCanceledException) { }
        }, token);
    }

    [RelayCommand]
    private void Apply()
    {
        FlushToState();
    }

    // ========= Commands: Compute =========
    [RelayCommand]
    private async Task RecomputeTvd() => await RecomputeCoreAsync(force: true);

    private async Task RecomputeCoreAsync(bool force)
    {
        // guard
        if ((!force && !AutoComputeTvd) || Surveys.Count == 0)
            return;

        IsBusy = true;

        try
        {
            // 1) do heavy work off the UI thread
            var input = Surveys.ToList(); // snapshot
            var results = await Task.Run(() =>
            {
                var r = _traj.Compute(input);
                if (r is null || r.Count != input.Count)
                {
                    // fallback to in-place, but on a clone
                    // then map back to a list of TVDs
                    _traj.ComputeTVD(input);
                    return input.Select(s => s.Tvd_m).ToList();
                }
                return r.Select(p => p.TVD_m).ToList();
            });

            // 2) apply results on the UI thread
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                for (int i = 0; i < Math.Min(Surveys.Count, results.Count); i++)
                    Surveys[i].Tvd_m = results[i];

                OnPropertyChanged(nameof(Surveys));
            });
            FlushToState();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Recompute] ERROR: {ex}");
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false);
        }
    }

    // ========= Commands: Add / Delete / Move =========
    [RelayCommand]
    private void AddRow()
    {
        double md = Surveys.Count == 0 ? 0 :
                    Math.Round(Surveys[^1].Md_m + 100.0, 1); // +100 m default step
        var inc = Surveys.Count == 0 ? 0 : Surveys[^1].Inc_deg;
        var azi = Surveys.Count == 0 ? 0 : Surveys[^1].Azi_deg;

        var s = new SurveyStation { Md_m = md, Inc_deg = inc, Azi_deg = azi, Tvd_m = 0 };
        Surveys.Add(s);
        Selected = s;

        DebouncedAutoRecompute();
    }

    [RelayCommand]
    private void DeleteRow(SurveyStation? row)
    {
        if (row is null) return;
        Surveys.Remove(row);
        if (ReferenceEquals(row, Selected)) Selected = null;
        DebouncedAutoRecompute();
    }

    [RelayCommand]
    private void MoveUp(SurveyStation? row)
    {
        if (row is null) return;
        int i = Surveys.IndexOf(row);
        if (i > 0) Surveys.Move(i, i - 1);
        DebouncedAutoRecompute();
    }

    [RelayCommand]
    private void MoveDown(SurveyStation? row)
    {
        if (row is null) return;
        int i = Surveys.IndexOf(row);
        if (i >= 0 && i < Surveys.Count - 1) Surveys.Move(i, i + 1);
        DebouncedAutoRecompute();
    }

    [RelayCommand]
    private void ClearAll()
    {
        UnhookCollection(Surveys);
        Surveys.Clear();
        HookCollection(Surveys);
        Selected = null;
        OnPropertyChanged(nameof(Surveys));
    }
    
    [RelayCommand]
    private void SortByMd()
    {
        if (Surveys == null || Surveys.Count == 0) return;

        var sorted = Surveys
            .OrderBy(s => s.Md_m)
            .ToList();

        Surveys.Clear();
        foreach (var s in sorted)
            Surveys.Add(s);
    }
}