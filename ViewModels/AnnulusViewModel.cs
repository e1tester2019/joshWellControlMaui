using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoshWellControl.Models;

namespace JoshWellControl.ViewModels;

public sealed partial class AnnulusViewModel : ObservableObject
	{
		[ObservableProperty] private ObservableCollection<Models.Models.AnnulusSection> sections = new();
		[ObservableProperty] private Models.Models.AnnulusSection? selected;
		
		private readonly ProjectState _state;

		public AnnulusViewModel(ProjectState state)
		{
			_state = state;
			Sections = _state.Annulus;
		}

		[RelayCommand]
		private void AddSection()
		{
			double from = Sections.Count == 0 ? 0.0 : Sections[^1].ToMD_m;
			double to = from + 200.0; // default ~ one casing joint span, tweak as you like
			Sections.Add(new Models.Models.AnnulusSection
			{
				Name = "Open Hole",
				FromMD_m = from,
				ToMD_m = to,
				HoleOrCasingOD_mm = 216.0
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
		private void DeleteRow(Models.Models.AnnulusSection? row)
		{
			if (row is null) return;
			Sections.Remove(row);
			if (ReferenceEquals(Selected, row)) Selected = null;
		}

		[RelayCommand]
		private void MoveUp(Models.Models.AnnulusSection? row)
		{
			if (row is null) return;
			int i = Sections.IndexOf(row);
			if (i > 0) Sections.Move(i, i - 1);
		}

		[RelayCommand]
		private void MoveDown(Models.Models.AnnulusSection? row)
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
			// Ensure strictly increasing, non-overlapping, and clamp lengths to >= minimal epsilon
			SortByFromMd();
			for (int i = 0; i < Sections.Count; i++)
			{
				var s = Sections[i];
				if (s.ToMD_m <= s.FromMD_m)
					s.ToMD_m = s.FromMD_m + 1.0;

				if (i < Sections.Count - 1 && Sections[i + 1].FromMD_m < s.ToMD_m)
					Sections[i + 1].FromMD_m = s.ToMD_m;
			}

			OnPropertyChanged(nameof(Sections));
		}
	}