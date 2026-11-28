using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DuplicateFinder.Core;
using Microsoft.VisualBasic.FileIO; // Recycle Bin support
using Microsoft.Win32;

namespace DuplicateFinder.GUI;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<string> _folders = [];
    private readonly ObservableCollection<DuplicateGroupViewModel> _groups = [];

    private readonly AppSettings _settings = AppSettings.Load();

    private CancellationTokenSource? _cts;

    public MainWindow()
    {
        InitializeComponent();
        FoldersList.ItemsSource = _folders;
        ResultsTree.ItemsSource = _groups;
        UseCacheCheck.IsChecked = _settings.UseCache;
        CachePathBox.Text = _settings.CachePath;
        UpdateSummary();
    }

    protected override void OnClosed(EventArgs e)
    {
        SaveCacheSettings();
        base.OnClosed(e);
    }

    // =====================================================================
    // ÁREA 2 — Hash cache (SQLite)
    // =====================================================================
    private void BrowseCache_Click(object sender, RoutedEventArgs e)
    {
        string current = CurrentCachePath();
        var dialog = new SaveFileDialog
        {
            Title = "Arquivo do cache de hashes",
            Filter = "Banco SQLite (*.db)|*.db|Todos os arquivos (*.*)|*.*",
            DefaultExt = ".db",
            OverwritePrompt = false, // choosing an existing cache means "reuse it".
            FileName = Path.GetFileName(current),
            InitialDirectory = Path.GetDirectoryName(current) is { } dir && Directory.Exists(dir)
                ? dir
                : AppSettings.AppDataDirectory
        };

        if (dialog.ShowDialog(this) == true)
        {
            CachePathBox.Text = dialog.FileName;
            SaveCacheSettings();
        }
    }

    private void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        string path = CurrentCachePath();
        if (!File.Exists(path))
        {
            StatusText.Text = "O cache já está vazio.";
            return;
        }

        var confirm = MessageBox.Show(this,
            $"Apagar o cache de hashes?\n\n{path}\n\n" +
            "A próxima varredura vai reler todos os arquivos.",
            "Limpar cache", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            HashCache.Clear(path);
            StatusText.Text = "Cache de hashes apagado.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Limpar cache",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>The path in the box, or the default one when the box is empty.</summary>
    private string CurrentCachePath()
    {
        string text = CachePathBox.Text.Trim();
        if (text.Length == 0)
        {
            text = AppSettings.DefaultCachePath;
            CachePathBox.Text = text;
        }
        return text;
    }

    private void SaveCacheSettings()
    {
        _settings.UseCache = UseCacheCheck.IsChecked == true;
        _settings.CachePath = CurrentCachePath();
        _settings.Save();
    }

    // =====================================================================
    // ÁREA 1 — Folder queue (add / remove / clear / drag & drop)
    // =====================================================================
    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Selecione uma pasta para verificar",
            Multiselect = true
        };

        if (dialog.ShowDialog(this) == true)
            foreach (var folder in dialog.FolderNames)
                AddFolderIfNew(folder);
    }

    private void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in FoldersList.SelectedItems.Cast<string>().ToList())
            _folders.Remove(item);
    }

    private void ClearFolders_Click(object sender, RoutedEventArgs e) => _folders.Clear();

    private void FoldersList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void FoldersList_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        var dropped = (string[])e.Data.GetData(DataFormats.FileDrop);
        foreach (var path in dropped)
        {
            // Accept a dropped folder directly, or the parent folder of a dropped file.
            if (Directory.Exists(path))
                AddFolderIfNew(path);
            else if (File.Exists(path))
            {
                var parent = Path.GetDirectoryName(path);
                if (parent is not null) AddFolderIfNew(parent);
            }
        }
    }

    private void AddFolderIfNew(string folder)
    {
        if (!_folders.Any(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)))
            _folders.Add(folder);
    }

    // =====================================================================
    // ÁREA 3 — Execution (scan / cancel) with IProgress + CancellationToken
    // =====================================================================
    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_folders.Count == 0)
        {
            MessageBox.Show(this, "Adicione ao menos uma pasta.", "Duplicate Finder",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ScanOptions options;
        try
        {
            options = BuildOptions();
        }
        catch (FormatException)
        {
            MessageBox.Show(this, "Tamanho mínimo inválido.", "Duplicate Finder",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SaveCacheSettings();
        _groups.Clear();
        UpdateSummary();
        SetBusy(true);
        _cts = new CancellationTokenSource();

        // Progress marshals automatically back to the UI thread.
        var progress = new Progress<ScanProgress>(OnProgress);

        try
        {
            var scanner = new DuplicateScanner();

            // The whole engine runs off the UI thread so the window stays responsive.
            var results = await Task.Run(
                () => scanner.ScanAsync(options, progress, _cts.Token), _cts.Token);

            foreach (var group in results)
            {
                var vm = new DuplicateGroupViewModel(group);
                vm.BlockedSelection += OnBlockedSelection;
                _groups.Add(vm);
            }

            UpdateSummary();
            StatusText.Text = _groups.Count == 0
                ? "Nenhuma duplicata encontrada."
                : $"{_groups.Count} grupo(s) de duplicatas encontrado(s).";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Varredura cancelada.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Erro na varredura",
                MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText.Text = "Erro durante a varredura.";
        }
        finally
        {
            SetBusy(false);
            _cts.Dispose();
            _cts = null;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        StatusText.Text = "Cancelando...";
    }

    private void OnProgress(ScanProgress p)
    {
        StatusText.Text = p.Message;

        // Indeterminate during enumeration (phase 1), determinate while hashing.
        Progress.IsIndeterminate = p.IsIndeterminate;
        if (!p.IsIndeterminate)
            Progress.Value = p.Percentage;
    }

    private ScanOptions BuildOptions()
    {
        long unitMultiplier = (MinSizeUnit.SelectedIndex switch
        {
            0 => 1024L,                  // KB
            2 => 1024L * 1024 * 1024,    // GB
            _ => 1024L * 1024            // MB (default)
        });
        long minSize = (long)(double.Parse(MinSizeBox.Text.Trim()) * unitMultiplier);

        var extensions = ExtensionsBox.Text
            .Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        return new ScanOptions
        {
            Directories = _folders.ToList(),
            MinimumFileSizeBytes = minSize,
            Extensions = extensions,
            Recursive = RecursiveCheck.IsChecked == true,
            HashCachePath = UseCacheCheck.IsChecked == true ? CurrentCachePath() : null
        };
    }

    private void SetBusy(bool busy)
    {
        ScanButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        FoldersList.IsEnabled = !busy;
        DeleteButton.IsEnabled = !busy;
        CachePanel.IsEnabled = !busy; // the DB is open while scanning.
        if (!busy)
            Progress.IsIndeterminate = false;
    }

    // =====================================================================
    // ÁREA 4 — Results actions
    // =====================================================================
    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsTree.SelectedItem is not DuplicateFileViewModel file)
        {
            MessageBox.Show(this, "Selecione um arquivo na árvore de resultados.",
                "Abrir local", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            // Open Explorer with the file pre-selected.
            Process.Start(new ProcessStartInfo("explorer.exe",
                $"/select,\"{file.FullPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Abrir local",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// For each group, keep the oldest file and select every other copy. Because the
    /// oldest is left unselected, this can never violate the Golden Rule.
    /// </summary>
    private void SelectAllButOldest_Click(object sender, RoutedEventArgs e)
    {
        foreach (var group in _groups)
        {
            DuplicateFileViewModel? oldest = group.Files
                .OrderBy(f => f.Model.LastWriteTimeUtc)
                .FirstOrDefault();

            foreach (var file in group.Files)
                file.SetSelectedInternal(!ReferenceEquals(file, oldest));

            group.OnChildSelectionChanged();
        }
        UpdateSummary();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var group in _groups)
        {
            foreach (var file in group.Files)
                file.SetSelectedInternal(false);
            group.OnChildSelectionChanged();
        }
        UpdateSummary();
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var selected = _groups
            .SelectMany(g => g.Files.Where(f => f.IsSelected))
            .ToList();

        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Nenhum arquivo selecionado.", "Deletar",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Defense in depth: the Golden Rule is enforced at selection time, but verify
        // once more that no group would be fully wiped before we touch the disk.
        var unsafeGroups = _groups
            .Where(g => g.Files.Count > 0 && g.Files.All(f => f.IsSelected))
            .ToList();
        if (unsafeGroups.Count > 0)
        {
            MessageBox.Show(this,
                "Operação bloqueada: ao menos uma cópia de cada grupo deve permanecer.",
                "Regra de segurança", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        long totalBytes = selected.Sum(f => f.Model.SizeBytes);
        var confirm = MessageBox.Show(this,
            $"Enviar {selected.Count} arquivo(s) ({ByteFormat.Humanize(totalBytes)}) " +
            "para a Lixeira?",
            "Confirmar exclusão", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        int deleted = 0;
        var failures = new List<string>();
        foreach (var file in selected)
        {
            try
            {
                // Recycle Bin (not permanent) for an extra safety net.
                FileSystem.DeleteFile(file.FullPath,
                    UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                deleted++;
                RemoveFileFromUi(file);
            }
            catch (Exception ex)
            {
                failures.Add($"{file.FileName}: {ex.Message}");
            }
        }

        UpdateSummary();
        StatusText.Text = $"{deleted} arquivo(s) enviado(s) para a Lixeira.";

        if (failures.Count > 0)
            MessageBox.Show(this,
                "Alguns arquivos não puderam ser removidos:\n\n" +
                string.Join("\n", failures.Take(15)),
                "Avisos", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Removes a deleted file from its group, dropping groups that fall below 2.</summary>
    private void RemoveFileFromUi(DuplicateFileViewModel file)
    {
        var group = file.Group;
        if (group is null) return;

        group.Files.Remove(file);
        if (group.Files.Count < 2)
            _groups.Remove(group);
        else
            group.OnChildSelectionChanged();
    }

    // =====================================================================
    // Shared UI helpers
    // =====================================================================
    private void OnBlockedSelection(object? sender, EventArgs e)
    {
        StatusText.Text = "🛡 Regra de ouro: pelo menos uma cópia (o original) " +
                          "deve permanecer desmarcada em cada grupo.";
    }

    private void UpdateSummary()
    {
        int totalFiles = _groups.Sum(g => g.FileCount);
        long reclaimable = _groups.Sum(g => g.ReclaimableBytes);
        int selected = _groups.Sum(g => g.SelectedCount);
        long selectedBytes = _groups
            .SelectMany(g => g.Files.Where(f => f.IsSelected))
            .Sum(f => f.Model.SizeBytes);

        SummaryText.Text = _groups.Count == 0
            ? "—"
            : $"{_groups.Count} grupos · {totalFiles} arquivos · " +
              $"recuperável {ByteFormat.Humanize(reclaimable)}";

        DeleteHint.Text = selected == 0
            ? string.Empty
            : $"{selected} selecionado(s) · {ByteFormat.Humanize(selectedBytes)}";
    }
}
