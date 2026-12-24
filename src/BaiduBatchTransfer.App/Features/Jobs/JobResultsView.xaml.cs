using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace BaiduBatchTransfer.App.Features.Jobs;

public partial class JobResultsView : UserControl
{
    public JobResultsView(JobResultsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        var detailColumns = ResultsGrid.Columns.Where(column => column.Visibility == Visibility.Collapsed).ToArray();
        DetailColumnsToggle.Click += (_, _) =>
        {
            foreach (var column in detailColumns)
                column.Visibility = DetailColumnsToggle.IsChecked ? Visibility.Visible : Visibility.Collapsed;
        };
        ResultsGrid.CommandBindings.Add(new CommandBinding(ApplicationCommands.Properties, (_, args) =>
        {
            if (args.Parameter is not JobResultRow { HasFailure: true } row) return;
            MessageBox.Show(Window.GetWindow(this), row.FailureReason, "失败原因", MessageBoxButton.OK, MessageBoxImage.Information);
            args.Handled = true;
        }));
    }
}
