using System.Collections.ObjectModel;

namespace JoshWellControl.Models;

public sealed class ProjectState
{
	// UI edits bind directly to these
	public ObservableCollection<SurveyStation> Surveys { get; set; } = new();
	public ObservableCollection<DrillStringSection> DrillString { get; } = new();
	public ObservableCollection<AnnulusSection> Annulus { get; } = new();

	public PressureWindow Window { get; } = new();  // pore/frac curves

	// Trip plan inputs (bind in UI)
	public SlugPlan Slug { get; } = new();
	public BackfillPlan Backfill { get; } = new();
	public TripSettings Settings { get; } = new();

	// Swab settings (we decided to use SwabInput directly)
	public SwabInput Swab { get; } = new();
}