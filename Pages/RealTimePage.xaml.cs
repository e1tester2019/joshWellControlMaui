using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;

namespace JoshWellControl.Pages;

public partial class RealTimePage : ContentPage
{
	public RealTimePage()
	{
		InitializeComponent();
	}

	public RealTimePage(TripStepBuilderViewModel vm)
	{
		InitializeComponent();
		BindingContext = vm;
	}
}