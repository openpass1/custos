using System.Collections.ObjectModel;
using Avalonia.Controls;

namespace Custos.Mac.Gui;

internal sealed partial class FormView : UserControl
{
    public FormView() => InitializeComponent();

    public ObservableCollection<FormItem> Items
    {
        get;
        init
        {
            field = value;
            List.ItemsSource = value;
        }
    } = null!;
}
