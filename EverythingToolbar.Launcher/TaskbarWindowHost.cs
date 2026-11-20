using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Interop;
using System.Windows.Threading;
using NLog;

namespace EverythingToolbar.Launcher
{
    internal sealed class TaskbarWindowHost
    {
        private static readonly ILogger Logger = ToolbarLogger.GetLogger<TaskbarWindowHost>();
        private const int AttachRetryCount = 5;
        private readonly WindowsPolicy _windowsPolicy;
        private readonly ISettings _settings;
        private readonly Dictionary<IntPtr, TaskbarWindow> _windows = new();
        private readonly DispatcherTimer _discoveryTimer = new() { Interval = TimeSpan.FromSeconds(2) };
        private HashSet<IntPtr> _lastTaskbars = new();
        private int _attachRetriesLeft;

        public TaskbarWindowHost(WindowsPolicy windowsPolicy, ISettings settings)
        {
            _windowsPolicy = windowsPolicy;
            _settings = settings;
            _discoveryTimer.Tick += (_, _) => RefreshTaskbars();
        }

        public bool IsRunning => _windows.Count > 0;

        public event Action? AttachAbandoned;

        public void Create()
        {
            if (!_windowsPolicy.IsTaskbarWindowActive())
                return;

            _attachRetriesLeft = AttachRetryCount;
            RefreshTaskbars();
            // Explorer can add or remove secondary taskbars without a display-settings change
            // (e.g. "Show my taskbar on all displays"). Only enumerate top-level HWNDs on a steady tick.
            _discoveryTimer.Start();
        }

        private void RefreshTaskbars()
        {
            if (!_windowsPolicy.IsTaskbarWindowActive())
                return;

            var taskbars = NativeMethods.EnumerateTaskbars(_settings.TaskbarWindowOnAllDisplays).ToHashSet();
            Reconcile(taskbars, NativeMethods.FindTaskbarHandle());
        }

        private void Reconcile(HashSet<IntPtr> taskbars, IntPtr primary)
        {
            if (!_lastTaskbars.SetEquals(taskbars))
            {
                _lastTaskbars = taskbars;
                _attachRetriesLeft = AttachRetryCount;
            }

            foreach (var handle in _windows.Keys.Except(taskbars).ToArray())
                CloseWindow(handle);

            if (_windows.Count > 0 && _windows.Count == taskbars.Count)
                return;

            if (_attachRetriesLeft < 0)
                return;

            if (_windowsPolicy.CanEnableTaskbarWindow())
            {
                foreach (var handle in taskbars)
                {
                    if (!_windows.ContainsKey(handle))
                        TryAttach(handle, isSecondary: handle != primary);
                }
            }

            if (!IsRunning || _windows.Count < taskbars.Count)
            {
                if (_attachRetriesLeft-- == 0 && !IsRunning)
                    AttachAbandoned?.Invoke();
            }
        }

        private void TryAttach(IntPtr handle, bool isSecondary)
        {
            TaskbarWindow? window = null;
            try
            {
                window = new TaskbarWindow(_windowsPolicy, _settings, handle, isSecondary);
                new WindowInteropHelper(window).EnsureHandle();
                if (window.IsAttachedToTaskbar)
                {
                    window.Show();
                    _windows.Add(handle, window);
                    window.Closed += OnWindowClosed;
                    return;
                }
                Logger.Warn("Explorer did not accept the search box on taskbar {Handle}", handle);
            }
            catch (Exception error)
            {
                Logger.Warn(error, "Could not attach search box to taskbar {Handle}", handle);
            }
            window?.Close();
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            if (sender is TaskbarWindow window)
            {
                window.Closed -= OnWindowClosed;
                _windows.Remove(window.TaskbarHandle);
                _attachRetriesLeft = AttachRetryCount;
            }
        }

        private void CloseWindow(IntPtr handle)
        {
            var window = _windows[handle];
            _windows.Remove(handle);
            window.Closed -= OnWindowClosed;
            window.Close();
        }

        public void Close()
        {
            _discoveryTimer.Stop();
            foreach (var handle in _windows.Keys.ToArray())
                CloseWindow(handle);
        }

        public void HandleExplorerRestart()
        {
            if (!_windowsPolicy.IsTaskbarWindowActive())
                return;

            Close();
            _attachRetriesLeft = AttachRetryCount;
            _discoveryTimer.Start();
        }
    }
}
