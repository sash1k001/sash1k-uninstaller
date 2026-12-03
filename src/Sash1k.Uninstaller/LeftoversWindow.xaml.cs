using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using Sash1k.Uninstaller.Core;

namespace Sash1k.Uninstaller;

internal sealed partial class LeftoversWindow : Window
{
    private readonly Choice[] _choices;
    private bool _updatingSelection;

    internal LeftoversWindow(InstalledApp app, IReadOnlyList<LeftoverItem> items)
    {
        InitializeComponent();
        _choices = items.Select(item => new Choice(item)).ToArray();
        foreach (var choice in _choices)
            choice.PropertyChanged += OnChoiceChanged;
        AppName.Text = app.Name;
        Choices.ItemsSource = _choices;
        SelectAllBox.IsEnabled = _choices.Length > 0;
        SelectAllBox.Checked += OnSelectAllChanged;
        SelectAllBox.Unchecked += OnSelectAllChanged;
        SelectAllBox.Indeterminate += OnSelectAllChanged;
        UpdateSelection();
    }

    internal IReadOnlyList<LeftoverItem> SelectedItems { get; private set; } = [];

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        bool dark = TryFindResource("WindowBrush") is SolidColorBrush brush && brush.Color.R < 128;
        Appearance.ApplyCaption(this, dark);
    }

    private void OnSelectAllChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingSelection)
            return;

        bool select = _choices.Any(choice => !choice.IsSelected);
        _updatingSelection = true;
        try
        {
            foreach (var choice in _choices)
                choice.IsSelected = select;
        }
        finally
        {
            _updatingSelection = false;
        }
        UpdateSelection();
    }

    private void OnChoiceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_updatingSelection)
            UpdateSelection();
    }

    private void OnConfirmClicked(object sender, RoutedEventArgs e)
    {
        var selected = _choices.Where(choice => choice.IsSelected).Select(choice => choice.Item).ToArray();
        if (selected.Length == 0)
            return;

        SelectedItems = selected;
        DialogResult = true;
    }

    private void UpdateSelection()
    {
        int selected = _choices.Count(choice => choice.IsSelected);
        _updatingSelection = true;
        try
        {
            SelectAllBox.IsChecked = selected == 0 ? false : selected == _choices.Length ? true : null;
        }
        finally
        {
            _updatingSelection = false;
        }
        ConfirmButton.IsEnabled = selected > 0;
        SelectionCount.Text = $"Выбрано {selected} из {_choices.Length}";
        UIElementAutomationPeer.FromElement(SelectionCount)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private sealed class Choice(LeftoverItem item) : INotifyPropertyChanged
    {
        private bool _isSelected;

        public event PropertyChangedEventHandler? PropertyChanged;

        public LeftoverItem Item { get; } = item;

        public string KindLabel => Item.Kind switch
        {
            LeftoverKind.File => "Файл",
            LeftoverKind.Folder => "Папка",
            LeftoverKind.Registry => "Ключ реестра",
            _ => "Остаток приложения"
        };

        public string AccessibleName => $"{KindLabel}, {Item.Location}";

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                    return;

                _isSelected = value;
                PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
            }
        }
    }
}
