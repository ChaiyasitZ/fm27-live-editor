using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FMOpenEditor.App.Services;
using FMOpenEditor.App.ViewModels;

namespace FMOpenEditor.App.Views;

public partial class EntityEditorView : UserControl
{
    private EntityEditorViewModel? _vm;
    private Flyout? _openRefFlyout;

    public EntityEditorView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null) _vm.PropertyChanged -= OnViewModelChanged;
            _vm = DataContext as EntityEditorViewModel;
            if (_vm is not null) _vm.PropertyChanged += OnViewModelChanged;
        };
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(EntityEditorViewModel.SelectedGroup)) return;
        // The fields of the newly chosen tab slide up into place.
        var content = Tabs.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault(p => p.Name == "PART_SelectedContentHost");
        if (content is not null) Motion.Enter(content, offsetY: 10, milliseconds: 240);
    }

    private async void OnCopyId(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(_vm.Entity.Id.ToString());
        _vm.NotifyCopiedId();
    }

    private void OnRefPickerOpening(object? sender, EventArgs e)
    {
        if (sender is not Flyout flyout) return;
        _openRefFlyout = flyout;
        if (flyout.Target?.DataContext is ReferenceEditorViewModel vm)
            vm.PrepareSearch();
        Dispatcher.UIThread.Post(() =>
        {
            if (flyout.Content is Control content
                && content.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is { } searchBox)
            {
                searchBox.Focus();
                searchBox.SelectAll();
            }
        }, DispatcherPriority.Input);
    }

    private void OnRefPickerClosed(object? sender, EventArgs e)
    {
        if (ReferenceEquals(_openRefFlyout, sender)) _openRefFlyout = null;
    }

    private void OnRefItemPicked(object? sender, RoutedEventArgs e)
    {
        var flyout = _openRefFlyout;
        if (flyout is not null) Dispatcher.UIThread.Post(() => flyout.Hide());
    }
}
