using System.Collections.Generic;

namespace JoshWellControl.Models;

public sealed class TripInputs
{
	public IList<SurveyStation> Surveys { get; set; } = new List<SurveyStation>();
	public IList<DrillStringSection> DrillString { get; set; } = new List<DrillStringSection>();
	public IList<AnnulusSection> Annulus { get; set; } = new List<AnnulusSection>();

	public SlugPlan Slug { get; set; } = new();
	public BackfillPlan Backfill { get; set; } = new();
	public TripSettings Settings { get; set; } = new();
	public PressureWindow Window { get; set; } = new();
	
	public required double HoleBottomMD_m { get; init; }  // open-hole bottom MD (usually initial bit MD)
}