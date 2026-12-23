using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using EverythingToolbar.Controls;
using NLog;

namespace EverythingToolbar.Services
{
    public sealed class SearchWindowController : ObservableObject, ISearchWindowController
    {
        private enum WindowState
        {
            Hidden,
            Visible,
            HidingAnimation,
        }

        private const double DebounceMs = 500;
        private static readonly ILogger Logger = ToolbarLogger.GetLogger<SearchWindowController>();

        private SearchWindow? _window;
        private WindowState _state = WindowState.Hidden;
        private bool _structuralIconMode;
        private bool _temporaryPopupMode;
        private DateTime _lastHideStart = DateTime.MinValue;

        private readonly List<ToolbarControl> _toolbars = new();
        internal ToolbarControl? ActiveToolbar { get; private set; }
        private Action? _focusSelectedResult;

        public event EventHandler? Showing;
        public event EventHandler? Hiding;
        public event EventHandler? Hidden;
        public event EventHandler<bool>? ActiveChanged;
        public event EventHandler? SearchBoxFocused;

        public bool IsIconMode => _structuralIconMode || _temporaryPopupMode;

        private SearchWindow Window
        {
            get
            {
                if (_window == null)
                {
                    _window = Ioc.Default.GetRequiredService<SearchWindow>();
                    _window.Activated += OnWindowActivated;
                    _window.Deactivated += OnWindowDeactivated;
                    _window.Showing += OnWindowShowing;
                    _window.Hidden += OnWindowHidden;
                }

                return _window;
            }
        }

        public void SetIconMode(bool isIcon)
        {
            if (_structuralIconMode == isIcon)
                return;

            _structuralIconMode = isIcon;
            OnPropertyChanged(nameof(IsIconMode));
        }

        public void Show() => RunOnUi(() => ShowInternal(atCursor: false));

        public void Hide() => RunOnUi(HideInternal);

        public void Toggle() => RunOnUi(ToggleInternal);

        public void Dismiss() =>
            RunOnUi(() =>
            {
                var taskbar = Window.TaskbarHandle;
                if (taskbar != IntPtr.Zero)
                    NativeMethods.ForciblySetForegroundWindow(taskbar);
                else
                    NativeMethods.FocusTaskbarWindow();
                HideInternal();
            });

        public void ToggleSearchUi() =>
            RunOnUi(() =>
            {
                if (_state == WindowState.Hidden && _toolbars.Count > 1)
                {
                    var screen = Screen.FromPoint(Cursor.Position);
                    var toolbar = _toolbars.FirstOrDefault(t =>
                        HwndSource.FromVisual(t) is HwndSource source && Screen.FromHandle(source.Handle).Equals(screen)
                    );
                    SelectToolbar(toolbar ?? _toolbars[0]);
                }
                if (IsIconMode)
                    ToggleInternal();
                else if (ActiveToolbar?.IsSearchBoxFocused == true)
                    HideInternal();
                else
                    ActiveToolbar?.FocusSearchBox();
            });

        public void TogglePopupAtCursor() =>
            RunOnUi(() =>
            {
                if (_state == WindowState.Visible)
                {
                    HideInternal();
                    return;
                }

                // Ignore a toggle arriving right after a hide (e.g. clicking the icon to close reopens otherwise).
                if ((DateTime.Now - _lastHideStart).TotalMilliseconds < DebounceMs)
                    return;

                ShowStandaloneInternal();
            });

        public void ShowStandalone() => RunOnUi(ShowStandaloneInternal);

        public void FocusSearchBox() =>
            RunOnUi(() =>
            {
                if (IsIconMode)
                    Window.FocusSearchBox();
                else
                    ActiveToolbar?.FocusSearchBox();
            });

        public void FocusSelectedResult() => RunOnUi(() => _focusSelectedResult?.Invoke());

        public void PreWarm() => RunOnUi(() => Window.PreWarm());

        public void NotifyFocusLostToOutside() =>
            RunOnUi(() =>
            {
                // Keyboard focus leaving the window reports NewFocus == null even when it moves to our own
                // attached toolbar box, which lives in a separate top-level window. Defer the hide so focus
                // can settle before deciding whether focus has left the search UI.
                Window.Dispatcher.BeginInvoke(
                    new Action(() =>
                    {
                        // Settings can also lose activation to one of its WPF dialogs. The foreground window can be
                        // null while a window is losing activation.
                        var foregroundHandle = NativeMethods.GetForegroundWindow();
                        var foreground = foregroundHandle == IntPtr.Zero ? null : HwndSource.FromHwnd(foregroundHandle);
                        if (ActiveToolbar?.IsSearchBoxFocused == true || foreground?.Dispatcher == Window.Dispatcher)
                            return;

                        HideInternal();
                    }),
                    DispatcherPriority.Input
                );
            });

        public void NotifySearchBoxFocused() => SearchBoxFocused?.Invoke(this, EventArgs.Empty);

        internal void RegisterToolbar(ToolbarControl toolbar)
        {
            if (!_toolbars.Contains(toolbar))
                _toolbars.Add(toolbar);
            if (ActiveToolbar == null)
                SelectToolbar(toolbar);
        }

        internal void UnregisterToolbar(ToolbarControl toolbar)
        {
            _toolbars.Remove(toolbar);
            if (ActiveToolbar != toolbar)
                return;
            ActiveToolbar = null;
            if (!_temporaryPopupMode)
                HideInternal();
            SelectToolbar(_toolbars.FirstOrDefault());
        }

        private void SelectToolbar(ToolbarControl? toolbar)
        {
            ActiveToolbar = toolbar;
            SetIconMode(toolbar?.IsIconOnly ?? true);
        }

        internal void OpenFromToolbar(ToolbarControl toolbar, bool toggle)
        {
            bool move = ActiveToolbar != toolbar || _temporaryPopupMode;
            SelectToolbar(toolbar);
            SetTemporaryPopupMode(false);
            if (toggle && !move)
                ToggleInternal();
            else
                ShowInternal(atCursor: false, reposition: move);
        }

        public void RegisterResultsList(Action focusSelected)
        {
            if (_focusSelectedResult != null)
                Logger.Warn("A results list is already registered; overwriting.");

            _focusSelectedResult = focusSelected;
        }

        public void UnregisterResultsList(Action focusSelected)
        {
            if (ReferenceEquals(_focusSelectedResult, focusSelected))
                _focusSelectedResult = null;
        }

        private void ShowInternal(bool atCursor, bool reposition = false)
        {
            Window.Show(new ShowOptions(IsIconMode, atCursor), reposition);
            _state = WindowState.Visible;
        }

        private void ShowStandaloneInternal()
        {
            SetTemporaryPopupMode(true);
            ShowInternal(atCursor: true, reposition: true);
        }

        private void HideInternal()
        {
            if (_state != WindowState.Visible)
                return;

            _state = WindowState.HidingAnimation;
            _lastHideStart = DateTime.Now;
            Window.HideAnimated();
            Hiding?.Invoke(this, EventArgs.Empty);
        }

        private void ToggleInternal()
        {
            if (_state == WindowState.Hidden)
                ShowInternal(atCursor: false);
            else
                HideInternal();
        }

        private void SetTemporaryPopupMode(bool value)
        {
            if (_temporaryPopupMode == value)
                return;

            _temporaryPopupMode = value;
            OnPropertyChanged(nameof(IsIconMode));
        }

        private void OnWindowActivated(object? sender, EventArgs e)
        {
            ActiveChanged?.Invoke(this, true);

            if (IsIconMode)
                FocusSearchBox();
        }

        private void OnWindowDeactivated(object? sender, EventArgs e)
        {
            ActiveChanged?.Invoke(this, false);
        }

        private void OnWindowShowing(object? sender, ShowingEventArgs e)
        {
            Showing?.Invoke(this, EventArgs.Empty);
        }

        private void OnWindowHidden(object? sender, EventArgs e)
        {
            _state = WindowState.Hidden;
            SetTemporaryPopupMode(false);
            Hidden?.Invoke(this, EventArgs.Empty);
        }

        private void RunOnUi(Action action)
        {
            var dispatcher = Window.Dispatcher;
            if (dispatcher.CheckAccess())
                action();
            else
                dispatcher.BeginInvoke(action);
        }
    }
}
