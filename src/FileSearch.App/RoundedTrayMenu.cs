using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Wpf = System.Windows.Controls;

namespace FileSearch.App;

// Keep the existing commands; render only the tray popup with the shared WPF metrics.
internal class RoundedTrayMenu : IDisposable, Forms.IMessageFilter
{
    private readonly Forms.ContextMenuStrip _commands = new();
    private readonly Forms.Control _dispatcher = new();
    private readonly Func<bool> _isDark;
    private Wpf.ContextMenu? _popup;
    private bool _disposed;
    private bool _filterInstalled;

    public RoundedTrayMenu(Func<bool>? isDark = null)
    {
        _isDark = isDark ?? (() => false);
        _ = _dispatcher.Handle;
    }

    public Forms.ToolStripItemCollection Items => _commands.Items;
    public event CancelEventHandler? Opening;

    public void Show()
    {
        var anchor = TrayPopupPosition.Capture();
        if (!_disposed) _dispatcher.BeginInvoke(new Action(() => Open(anchor)));
    }

    private void Open(Point anchor)
    {
        if (_disposed || _popup?.IsOpen == true) return;
        var opening = new CancelEventArgs();
        Opening?.Invoke(this, opening);
        if (opening.Cancel || _disposed) return;
        var popup = CreatePopup();
        if (popup.Items.Count == 0) return;
        _popup = popup;
        popup.Opened += (_, _) => popup.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_disposed || !popup.IsOpen) return;
            if (PresentationSource.FromVisual(popup) is HwndSource source) SetForegroundWindow(source.Handle);
            popup.Focus();
        }));
        popup.Closed += (_, _) => RemoveKeyboardFilter();
        // WinForms hosts need the WPF keyboard-message bridge; WPF applications already have it.
        if (System.Windows.Application.Current == null)
        {
            Forms.Application.AddMessageFilter(this);
            _filterInstalled = true;
        }
        TrayPopupPosition.Show(popup, anchor);
    }

    internal Wpf.ContextMenu CreatePopup()
    {
        var popup = new Wpf.ContextMenu
        {
            Placement = PlacementMode.MousePoint,
            StaysOpen = false,
            HasDropShadow = false
        };
        popup.Resources = new ResourceDictionary
        {
            Source = new Uri("/FileSearch;component/TrayMenu.xaml", UriKind.Relative)
        };
        bool highContrast = SystemParameters.HighContrast;
        bool dark = _isDark();
        popup.Resources["ElevatedSurfaceBrush"] = highContrast ? SystemColors.MenuBrush : Brush(dark ? "#252629" : "#FFFFFF");
        popup.Resources["TextPrimaryBrush"] = highContrast ? SystemColors.MenuTextBrush : Brush(dark ? "#EEEFF1" : "#1F2328");
        popup.Resources["TextSecondaryBrush"] = highContrast ? SystemColors.GrayTextBrush : Brush(dark ? "#9BA1AA" : "#68717D");
        popup.Resources["InputSurfaceBrush"] = highContrast ? SystemColors.HighlightBrush : Brush(dark ? "#36383D" : "#F3F4F6");
        popup.Resources["MenuHoverTextBrush"] = highContrast ? SystemColors.HighlightTextBrush : popup.Resources["TextPrimaryBrush"];
        popup.Resources["MenuSeparatorBrush"] = highContrast ? SystemColors.MenuTextBrush : Brush(dark ? "#454850" : "#D3E3FD");
        popup.Style = (Style)popup.Resources[typeof(Wpf.ContextMenu)];
        AddRows(popup.Items, Items, popup);
        popup.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Escape) return;
            popup.IsOpen = false;
            e.Handled = true;
        };
        return popup;
    }

    private void AddRows(Wpf.ItemCollection target, Forms.ToolStripItemCollection commands, Wpf.ContextMenu popup)
    {
        foreach (Forms.ToolStripItem command in commands)
        {
            if (!command.Available) continue;
            if (command is Forms.ToolStripSeparator)
            {
                target.Add(new Wpf.Separator());
                continue;
            }
            var row = new Wpf.MenuItem
            {
                Header = command.Text,
                IsEnabled = command.Enabled,
                IsChecked = command is Forms.ToolStripMenuItem { Checked: true },
                Tag = command
            };
            if (command is Forms.ToolStripDropDownItem submenu && submenu.HasDropDownItems)
                AddRows(row.Items, submenu.DropDownItems, popup);
            else
                row.Click += (_, e) =>
                {
                    e.Handled = true;
                    popup.IsOpen = false;
                    // Finish the popup callback before any command can dispose the menu/application.
                    if (!_disposed) _dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!_disposed && !command.IsDisposed && command.Available && command.Enabled) command.PerformClick();
                    }));
                };
            target.Add(row);
        }
    }

    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));

    public bool PreFilterMessage(ref Forms.Message message)
    {
        if (_popup?.IsOpen != true || message.Msg < 0x0100 || message.Msg > 0x0109) return false;
        var msg = new MSG { hwnd = message.HWnd, message = message.Msg, wParam = message.WParam, lParam = message.LParam };
        return ComponentDispatcher.RaiseThreadMessage(ref msg);
    }

    private void RemoveKeyboardFilter()
    {
        if (!_filterInstalled) return;
        Forms.Application.RemoveMessageFilter(this);
        _filterInstalled = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_popup != null) _popup.IsOpen = false;
        RemoveKeyboardFilter();
        _commands.Dispose();
        _dispatcher.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);
}
