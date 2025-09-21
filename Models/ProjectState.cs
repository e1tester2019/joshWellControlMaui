using System.Collections.ObjectModel;

namespace JoshWellControl.Models;

public sealed class ProjectState
{
	// UI edits bind directly to these
	public ObservableCollection<SurveyStation> Surveys { get; set; } = new();
	public ObservableCollection<Models.DrillStringSection> DrillString { get; } = new();
	public ObservableCollection<Models.AnnulusSection> Annulus { get; } = new();

	public Models.PressureWindow Window { get; } = new();  // pore/frac curves

	// Trip plan inputs (bind in UI)
	public Models.SlugPlan Slug { get; } = new();
	public Models.BackfillPlan Backfill { get; } = new();
	public Models.TripSettings Settings { get; } = new();

	// Swab settings (we decided to use SwabInput directly)
	public Models.SwabInput Swab { get; } = new();
}