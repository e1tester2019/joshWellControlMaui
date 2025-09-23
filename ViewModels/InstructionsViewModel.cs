using System;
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
		var inputs = new TripInputs
		{
			Surveys = _state.Surveys,
			DrillString = _state.DrillString,
			Annulus = _state.Annulus,
			Slug = _state.Slug,
			Backfill = _state.Backfill,
			Settings = _state.Settings,
			Window = _state.Window,
			HoleBottomMD_m = _state.DrillString.Max(x => x.ToMD_m),
		};

		//var (ok, msg) = _engine.ValidateInputs(inputs);
		// if (!ok)
		// {
		// 	InstructionText = $"Validation failed: {msg}";
		// 	return;
		// }

		//var steps = _engine.Run(inputs);
		//InstructionText = _svc.Build(inputs, steps, _state.Window, StandLength_m, RecommendedSABP_kPa);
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