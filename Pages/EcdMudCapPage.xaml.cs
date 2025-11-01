using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;

namespace JoshWellControl.Pages;

public partial class EcdMudCapPage : ContentPage
{
	public EcdMudCapPage()
	{
		InitializeComponent();
	}
	
	public EcdMudCapPage(EcdMudCapViewModel vm)
	{
		InitializeComponent();
		BindingContext = vm;
	}
}