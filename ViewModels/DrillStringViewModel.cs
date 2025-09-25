using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using JoshWellControl.Models;
using JoshWellControl.Services;
using CommunityToolkit.Mvvm.Messaging.Messages;

namespace JoshWellControl.ViewModels;

public sealed class DrillStringAppliedMessage : ValueChangedMessage<DateTime>
{
	public DrillStringAppliedMessage(DateTime when) : base(when)
	{
	}
}

public sealed partial class DrillStringViewModel : StateBackedViewModel
{
	[ObservableProperty] private ObservableCollection<DrillStringSection> sections = new();
	[ObservableProperty] private double totalLength_m;
	[ObservableProperty] private DrillStringSection? selected;

	public DrillStringViewModel(ProjectState state, DefaultsService storage, IMessenger? bus = null)
		: base(state, storage, bus)
	{
		LoadFromState();
	}

	public override void LoadFromState()
	{
		Sections = State.DrillString;
		RecalcTotal();
	}

	public override void FlushToState()
	{
		State.DrillString = Sections;
		RecalcTotal();
		Save();
	}

	[RelayCommand]
	private void Apply()
	{
		FlushToState();
		Bus.Send(new DrillStringAppliedMessage(DateTime.UtcNow));
		System.Diagnostics.Debug.WriteLine($"Sent DrillStringAppliedMessage at {DateTime.UtcNow}");
		System.Diagnostics.Debug.WriteLine(
			$"Message type: {typeof(DrillStringAppliedMessage).AssemblyQualifiedName}");
	}

	[RelayCommand]
	private void RemoveSection(DrillStringSection s)
	{
		Sections.Remove(s);
		RecalcTotal();
	}

	[RelayCommand]
	private async Task ImportCsv()
	{
		/* ... */
	}

	[RelayCommand]
	private async Task ExportCsv()
	{
		/* ... */
	}

	private void RecalcTotal() => TotalLength_m = Sections.Sum(s => s.ToMD_m - s.FromMD_m);

	[RelayCommand]
	private void AddSection()
	{
		double from = Sections.Count == 0 ? 0 : Sections[^1].ToMD_m;
		double to = from + 90; // default ~ one stand
		Sections.Add(new DrillStringSection
		{
			FromMD_m = from,
			ToMD_m = to,
			Tubular = new Tubular
				{ Name = "DP", OuterDiameter_mm = 127, InnerDiameter_mm = 108, Length_m = to - from }
		});
		Normalize();
	}

	[RelayCommand]
	private void DeleteSelected()
	{
		if (Selected is null) return;
		Sections.Remove(Selected);
		Selected = null;
	}

	[RelayCommand]
	private void DeleteRow(DrillStringSection? row)
	{
		if (row is null) return;
		Sections.Remove(row);
		if (ReferenceEquals(Selected, row)) Selected = null;
	}

	[RelayCommand]
	private void MoveUp(DrillStringSection? row)
	{
		if (row is null) return;
		int i = Sections.IndexOf(row);
		if (i > 0) Sections.Move(i, i - 1);
	}

	[RelayCommand]
	private void MoveDown(DrillStringSection? row)
	{
		if (row is null) return;
		int i = Sections.IndexOf(row);
		if (i >= 0 && i < Sections.Count - 1) Sections.Move(i, i + 1);
	}

	[RelayCommand]
	private void SortByFromMd()
	{
		var sorted = Sections.OrderBy(s => s.FromMD_m).ToList();
		Sections.Clear();
		foreach (var s in sorted) Sections.Add(s);
	}

	[RelayCommand]
	private void Normalize()
	{
		SortByFromMd();

		for (int i = 0; i < Sections.Count; i++)
		{
			var s = Sections[i];

			if (s.ToMD_m <= s.FromMD_m)
				s.ToMD_m = s.FromMD_m + 1.0;

			if (i < Sections.Count - 1 && Sections[i + 1].FromMD_m < s.ToMD_m)
				Sections[i + 1].FromMD_m = s.ToMD_m;

			if (i < Sections.Count - 1 && Sections[i + 1].FromMD_m > s.ToMD_m)
				s.ToMD_m = Sections[i + 1].FromMD_m;

			// If you mirror MD span into Tubular.Length_m:
			s.Tubular.Length_m = s.ToMD_m - s.FromMD_m; // this will also trigger Length_m via the handler
		}
	}
}