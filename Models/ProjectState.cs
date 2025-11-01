using System;
using System.Collections.ObjectModel;

namespace JoshWellControl.Models;

public sealed class ProjectState
{
	public Guid Id { get; } = Guid.NewGuid();

	// UI edits bind directly to these
	public ObservableCollection<SurveyStation> Surveys { get; set; } = new();
	public ObservableCollection<DrillStringSection> DrillString { get; set; } = new();
	public ObservableCollection<AnnulusSection> Annulus { get; set; } = new();

	public PressureWindow Window { get; set; } = new();  // pore/frac curves

	// Trip plan inputs (bind in UI)
	public SlugPlan Slug { get; set; } = new();
	public BackfillPlan Backfill { get; set; } = new();
	public TripSettings Settings { get; set; } = new();

	// Swab settings (we decided to use SwabInput directly)
	public SwabInput Swab { get; set; } = new();
	
	// ✅ NEW: persisted ECD Mud Cap configuration (design inputs and results)
	//public EcdMudCapState EcdMudCap { get; set; } = new();
}