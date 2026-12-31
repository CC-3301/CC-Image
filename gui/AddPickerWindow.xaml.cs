using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ImageUpscaleGui;

// 选择窗口里的一行：文件夹或文件
public sealed class PickerEntry : INotifyPropertyChanged
{
    public string Name { get; init; }
    public string FullPath { get; init; }
    public bool IsDirectory { get; init; }
    public string KindLabel => IsDirectory ? "文件夹" : "文件";

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler PropertyChanged;
}

public partial class AddPickerWindow : Window
{
    // 已选项（跨目录保留），按完整路径去重且大小写不敏感
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);

    private string _currentDirectory;

    // 点「确定」时带出给调用方的选中路径（文件与文件夹原样，由调用方展开文件夹）
    public IReadOnlyList<string> SelectedPaths { get; private set; }

    public AddPickerWindow()
    {
        InitializeComponent();
        var start = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(start) || !Directory.Exists(BatchRenamePath.ToExtended(start)))
            start = Environment.CurrentDirectory;
        NavigateTo(start);
    }

    private void NavigateTo(string directory)
    {
        _currentDirectory = Path.TrimEndingDirectorySeparator(directory);
        PathBox.Text = _currentDirectory;
        UpButton.IsEnabled = BatchRenamePath.GetParentDirectory(_currentDirectory) != null;
        ErrorText.Text = "";
        LoadEntries();
    }

    private void LoadEntries()
    {
        var folders = new List<PickerEntry>();
        var files = new List<PickerEntry>();
        string[] raw;
        try
        {
            raw = Directory.GetFileSystemEntries(BatchRenamePath.ToExtended(_currentDirectory));
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            raw = Array.Empty<string>();
        }
        foreach (var entry in raw)
        {
            var plain = BatchRenamePath.StripExtended(entry);
            bool isDirectory;
            try
            {
                isDirectory = (File.GetAttributes(BatchRenamePath.ToExtended(plain)) & FileAttributes.Directory) != 0;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                continue;
            }
            var row = new PickerEntry
            {
                Name = Path.GetFileName(plain),
                FullPath = plain,
                IsDirectory = isDirectory,
                IsSelected = _selected.Contains(plain),
            };
            (isDirectory ? folders : files).Add(row);
        }
        folders.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.Name, b.Name));
        files.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.Name, b.Name));

        var rows = new List<PickerEntry>(folders.Count + files.Count);
        rows.AddRange(folders);
        rows.AddRange(files);
        EntryList.ItemsSource = rows;
        EmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelectedCount();
    }

    private void UpdateSelectedCount() => SelectedCountText.Text = $"已选 {_selected.Count} 项";

    // 单击行切换选中（可多选）；双击文件夹进入该目录，且不改变该行的选中状态
    private void OnEntryClick(object sender, MouseButtonEventArgs e)
    {
        var entry = FindEntry(e.OriginalSource as DependencyObject);
        if (entry == null)
            return;
        e.Handled = true;
        if (e.ClickCount >= 2)
        {
            // 双击的第一次点击已切换选中，这里还原后只处理文件夹进入目录
            ToggleSelected(entry);
            if (entry.IsDirectory)
                NavigateTo(entry.FullPath);
            return;
        }
        ToggleSelected(entry);
    }

    private void ToggleSelected(PickerEntry entry)
    {
        entry.IsSelected = !entry.IsSelected;
        if (entry.IsSelected)
            _selected.Add(entry.FullPath);
        else
            _selected.Remove(entry.FullPath);
        ErrorText.Text = "";
        UpdateSelectedCount();
    }

    private PickerEntry FindEntry(DependencyObject source)
    {
        if (source == null)
            return null;
        var container = ItemsControl.ContainerFromElement(EntryList, source) as ListBoxItem;
        return container?.DataContext as PickerEntry;
    }

    private void OnUp(object sender, RoutedEventArgs e)
    {
        var parent = BatchRenamePath.GetParentDirectory(_currentDirectory);
        if (parent != null)
            NavigateTo(parent);
    }

    // 路径栏回车跳转：目标不存在或不是目录时提示「路径不存在」并留在原目录
    private void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        var target = BatchRenamePath.NormalizeInputPath(PathBox.Text);
        if (target == null || !Directory.Exists(BatchRenamePath.ToExtended(target)))
        {
            ErrorText.Text = "路径不存在";
            return;
        }
        NavigateTo(target);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_selected.Count == 0)
        {
            ErrorText.Text = "请先选择文件或文件夹";
            return;
        }
        SelectedPaths = new List<string>(_selected);
        DialogResult = true;
    }
}
