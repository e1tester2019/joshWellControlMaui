using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;

namespace JoshWellControl.ViewModels;

	public sealed partial class DrillStringViewModel : ObservableObject
	{
		[ObservableProperty] private ObservableCollection<Models.Models.DrillStringSection> sections = new();
		[ObservableProperty] private double totalLength_m;
		[ObservableProperty] private Models.Models.DrillStringSection? selected;
		
		private readonly ProjectState _state;

		public DrillStringViewModel(ProjectState state)
		{
			_state = state;
			Sections = _state.DrillString;
		}
		

		[RelayCommand]
		private void RemoveSection(Models.Models.DrillStringSection s)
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
			Sections.Add(new Models.Models.DrillStringSection
			{
				FromMD_m = from,
				ToMD_m = to,
				Tubular = new Models.Models.Tubular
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
		private void DeleteRow(Models.Models.DrillStringSection? row)
		{
			if (row is null) return;
			Sections.Remove(row);
			if (ReferenceEquals(Selected, row)) Selected = null;
		}

		[RelayCommand]
		private void MoveUp(Models.Models.DrillStringSection? row)
		{
			if (row is null) return;
			int i = Sections.IndexOf(row);
			if (i > 0) Sections.Move(i, i - 1);
		}

		[RelayCommand]
		private void MoveDown(Models.Models.DrillStringSection? row)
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
			// ensure non-overlap, strictly increasing, and keep Length_m consistent with MDs
			SortByFromMd();
			for (int i = 0; i < Sections.Count; i++)
			{
				var s = Sections[i];
				if (s.ToMD_m <= s.FromMD_m)
					s.ToMD_m = s.FromMD_m + 1; // minimal positive
				s.Tubular.Length_m = s.ToMD_m - s.FromMD_m;

				// prevent overlap with next
				if (i < Sections.Count - 1 && Sections[i + 1].FromMD_m < s.ToMD_m)
					Sections[i + 1].FromMD_m = s.ToMD_m;
			}

			OnPropertyChanged(nameof(Sections));
		}
	}