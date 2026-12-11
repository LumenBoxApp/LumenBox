using System.Windows;
using System.Windows.Input;
using LumenBox.Core;

namespace LumenBox.App;

/// <summary>Changes a user's maximum RAM and CPUs. If it is running, the service shuts it down cleanly, changes it and starts it again.</summary>
public partial class ResourcesWindow : Window
{
    // The same limits as the service (ServiceCore): RAM 2-24 GB, CPU 1-16 and never more than the PC has.
    private const int MinMem = 2, MaxMem = 24, MinCpu = 1, MaxCpu = 16;
    private readonly string _name;
    private readonly int? _curMem, _curCpu;
    private readonly int _maxCpu, _hostCpus;
    private readonly double _hostRamGB;
    private int _mem, _cpu;
    private bool _busy;

    public ResourcesWindow(string name, int? currentMemGB, int? currentCpu, bool running, int hostCpus)
    {
        InitializeComponent();
        _name = name;
        _curMem = currentMemGB;
        _curCpu = currentCpu;
        _hostCpus = hostCpus > 0 ? hostCpus : Environment.ProcessorCount;
        _maxCpu = Math.Min(MaxCpu, _hostCpus);
        _hostRamGB = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024 * 1024);
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Closing += (_, e) => e.Cancel = _busy;

        TitleText.Text = L.T("RAM and CPU of “{0}”", name);
        CurrentText.Text = L.T("Now: {0}  ·  {1}", currentMemGB is int m ? L.T("{0} GB", m) : L.T("RAM not available"), currentCpu is int c ? L.T("{0} CPUs", c) : L.T("CPUs not available"));
        RunningBox.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        _mem = Math.Clamp(currentMemGB ?? 8, MinMem, MaxMem);
        _cpu = Math.Clamp(currentCpu ?? 4, MinCpu, _maxCpu);
        UpdateNumbers();
    }

    private void UpdateNumbers()
    {
        MemText.Text = L.T("{0} GB", _mem);
        CpuText.Text = _cpu.ToString();
        MemDown.IsEnabled = !_busy && _mem > MinMem;
        MemUp.IsEnabled = !_busy && _mem < MaxMem;
        CpuDown.IsEnabled = !_busy && _cpu > MinCpu;
        CpuUp.IsEnabled = !_busy && _cpu < _maxCpu;

        bool same = _mem == _curMem && _cpu == _curCpu;
        var host = _hostRamGB > 0 ? L.T("The PC has {0:0} GB and {1} CPUs (at most {2} per user). ", _hostRamGB, _hostCpus, _maxCpu) : "";
        Hint.Text = host + L.T("RAM is a maximum: the light VM uses it on demand, and several users can add up to more than the PC has as long as they don’t all use it at once.");
        OkButton.IsEnabled = !_busy && !same;
        OkButton.Content = same ? L.T("No changes") : L.T("Change to {0} GB and {1} CPUs", _mem, _cpu);
    }

    private void MemDown_Click(object s, RoutedEventArgs e) { _mem = Math.Max(MinMem, _mem - (_mem > 8 ? 2 : 1)); UpdateNumbers(); }
    private void MemUp_Click(object s, RoutedEventArgs e) { _mem = Math.Min(MaxMem, _mem + (_mem >= 8 ? 2 : 1)); UpdateNumbers(); }
    private void CpuDown_Click(object s, RoutedEventArgs e) { _cpu = Math.Max(MinCpu, _cpu - 1); UpdateNumbers(); }
    private void CpuUp_Click(object s, RoutedEventArgs e) { _cpu = Math.Min(_maxCpu, _cpu + 1); UpdateNumbers(); }

    private async void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || (_mem == _curMem && _cpu == _curCpu)) return;
        StatusBorder.Visibility = Visibility.Collapsed;
        _busy = true;
        CloseButton.IsEnabled = false;
        UpdateNumbers();
        Cursor = Cursors.Wait;
        try
        {
            var r = await PipeClient.SendAsync(new PipeRequest(Commands.SetResources, _name) { MemoryGB = _mem, Cpu = _cpu }, 15_000);
            if (r.Ok) { _busy = false; DialogResult = true; return; }
            ShowError(r.Error ?? L.T("The service did not accept the action."));
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            _busy = false;
            Cursor = null;
            if (IsLoaded) { CloseButton.IsEnabled = true; UpdateNumbers(); }
        }
    }

    private void ShowError(string text) { StatusText.Text = "✖  " + text; StatusBorder.Visibility = Visibility.Visible; }
}
