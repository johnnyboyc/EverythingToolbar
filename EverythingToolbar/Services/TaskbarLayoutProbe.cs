using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using NLog;
using Windows.Win32;
using Windows.Win32.Foundation;
using AutomationCondition = System.Windows.Automation.Condition;

namespace EverythingToolbar.Services
{
    /// <summary>
    /// The bounds of the taskbar's icon cluster (Start button plus the task buttons) and the elements a
    /// window placed on the taskbar must not overlap, all in screen pixels.
    /// </summary>
    internal readonly record struct TaskbarLayout(Rect? IconCluster, IReadOnlyList<Rect> Obstacles, bool HasTray)
    {
        public bool IsMeasurable => IconCluster.HasValue || Obstacles.Count > 0;
    }

    /// <summary>
    /// Measures the Windows 11 taskbar through UI Automation. The element names and the tree shape below
    /// are the parts that vary between Windows builds.
    /// </summary>
    internal sealed class TaskbarLayoutProbe
    {
        private static readonly ILogger Logger = ToolbarLogger.GetLogger(nameof(TaskbarLayoutProbe));

        // Taskbar children wider than this much of the bar are containers spanning it, not icons.
        private const double MaxIconClusterChildWidthRatio = 0.6;

        private const string TaskbarFrameAutomationId = "TaskbarFrame";
        private const string SystemTrayIconAutomationId = "SystemTrayIcon";
        private const string NotifyItemIconAutomationId = "NotifyItemIcon";
        private const string WidgetsButtonAutomationId = "WidgetsButton";

        // Each property read through Current is its own cross-process call into Explorer, so the frame's children
        // are fetched with their bounds and ids in one call. Fewer calls also leave less room for an element to
        // disappear halfway through a reflow.
        private static readonly CacheRequest ChildBoundsRequest = CreateChildBoundsRequest();

        private IntPtr _cachedHandle;
        private AutomationElement? _cachedFrame;
        private AutomationElement[]? _cachedTrayIcons;

        /// <param name="refreshElements">
        /// False re-reads the positions of the elements found last time instead of searching for them
        /// again. Valid while a reflow is settling, where things move but none come or go.
        /// </param>
        /// <returns>Null if the measurement failed.</returns>
        public TaskbarLayout? Measure(IntPtr taskbarHandle, bool refreshElements, bool isSecondary)
        {
            var obstacles = new List<Rect>();
            Rect? iconCluster = null;

            // The notification area window covers the whole tray and is cheap to query. The automation
            // search below can briefly return nothing (e.g. while Explorer restarts), which would let the
            // box run to the taskbar edge.
            var notificationArea = GetNotificationAreaRect(taskbarHandle);
            if (notificationArea is { } trayRect)
                obstacles.Add(trayRect);

            bool hasTray = notificationArea.HasValue;

            try
            {
                var taskbar = AutomationElement.FromHandle(taskbarHandle);

                foreach (var icon in GetTrayIcons(taskbarHandle, taskbar, refreshElements, isSecondary))
                {
                    var iconRect = icon.Current.BoundingRectangle;
                    if (iconRect.Width > 0 && iconRect.Height > 0)
                    {
                        hasTray = true;
                        if (!IsInNotificationArea(iconRect, notificationArea))
                            obstacles.Add(iconRect);
                    }
                }

                var frame = GetFrame(taskbarHandle, taskbar);
                if (frame != null)
                {
                    var taskbarRect = taskbar.Current.BoundingRectangle;
                    bool isVertical = taskbarRect.Height > taskbarRect.Width;
                    double maxIconDimension =
                        (isVertical ? taskbarRect.Height : taskbarRect.Width) * MaxIconClusterChildWidthRatio;

                    AutomationElementCollection children;
                    using (ChildBoundsRequest.Activate())
                        children = frame.FindAll(TreeScope.Children, AutomationCondition.TrueCondition);

                    foreach (AutomationElement child in children)
                    {
                        var rect = child.Cached.BoundingRectangle;
                        if (rect.Width <= 0 || rect.Height <= 0)
                            continue;

                        var automationId = child.Cached.AutomationId;
                        if (
                            automationId is SystemTrayIconAutomationId or NotifyItemIconAutomationId
                            || (isSecondary && automationId is "SystemTrayFrame" or "DateTimeButton")
                        )
                        {
                            hasTray = true;
                            if (!IsInNotificationArea(rect, notificationArea))
                                obstacles.Add(rect);
                        }
                        else if (automationId is WidgetsButtonAutomationId)
                            obstacles.Add(rect);
                        else if ((isVertical ? rect.Height : rect.Width) <= maxIconDimension)
                            iconCluster = iconCluster.HasValue ? Rect.Union(iconCluster.Value, rect) : rect;
                    }
                }
            }
            catch (Exception ex)
            {
                // Most likely a cached element that went away with its taskbar; resolve them again next time.
                _cachedFrame = null;
                _cachedTrayIcons = null;
                Logger.Warn(ex, "Could not measure the taskbar layout");
                return null;
            }

            iconCluster ??= GetNativeIconCluster(taskbarHandle, isSecondary);
            return new TaskbarLayout(iconCluster, obstacles, hasTray);
        }

        /// <summary>
        /// Finding the frame is a full descendant walk, and it outlives every reflow, so it is resolved
        /// once per taskbar rather than on each measurement.
        /// </summary>
        private AutomationElement? GetFrame(IntPtr taskbarHandle, AutomationElement taskbar)
        {
            if (_cachedFrame == null || _cachedHandle != taskbarHandle)
            {
                _cachedFrame = taskbar.FindFirst(TreeScope.Descendants, ById(TaskbarFrameAutomationId));
                _cachedHandle = taskbarHandle;
            }

            return _cachedFrame;
        }

        /// <summary>
        /// Depending on the Windows build the tray icons sit outside the taskbar frame, so they are
        /// searched from the root rather than among the frame's children — the most expensive part of a
        /// measurement, and the tray does not move while task buttons reflow.
        /// </summary>
        private AutomationElement[] GetTrayIcons(
            IntPtr taskbarHandle,
            AutomationElement taskbar,
            bool refresh,
            bool isSecondary
        )
        {
            if (refresh || _cachedTrayIcons == null || _cachedHandle != taskbarHandle)
            {
                AutomationCondition condition = ById(SystemTrayIconAutomationId);
                if (isSecondary)
                    condition = new OrCondition(condition, ById("SystemTrayFrame"), ById("DateTimeButton"));

                _cachedTrayIcons = taskbar
                    .FindAll(TreeScope.Descendants, condition)
                    .Cast<AutomationElement>()
                    .ToArray();
                _cachedHandle = taskbarHandle;
            }

            return _cachedTrayIcons;
        }

        // Tray icons inside the notification area are already covered by it. Skipping them also ignores the
        // press animation of the "Show hidden icons" button, which briefly reports a larger rect.
        private static bool IsInNotificationArea(Rect iconRect, Rect? notificationArea) =>
            notificationArea is { } area && area.IntersectsWith(iconRect);

        /// <summary>The notification area's window, in screen pixels. A plain window lookup, so it is instant.</summary>
        public static Rect? GetNotificationAreaRect(IntPtr taskbarHandle)
        {
            var tray = (HWND)NativeMethods.FindWindowEx(taskbarHandle, IntPtr.Zero, "TrayNotifyWnd", null);
            return !tray.IsNull && PInvoke.IsWindowVisible(tray) ? GetBounds(tray) : null;
        }

        private static Rect? GetNativeIconCluster(IntPtr taskbar, bool isSecondary)
        {
            // Explorer maintains these native bounds even on builds that expose only the
            // XAML bridge to UI Automation. The Start proxy can be hidden and still sized.
            var start = NativeMethods.FindWindowEx(taskbar, IntPtr.Zero, "Start", null);
            var container = NativeMethods.FindWindowEx(taskbar, IntPtr.Zero, isSecondary ? "WorkerW" : "ReBarWindow32", null);
            if (!isSecondary && container != IntPtr.Zero)
                container = NativeMethods.FindWindowEx(container, IntPtr.Zero, "MSTaskSwWClass", null);
            if (container == IntPtr.Zero)
                return null;
            var buttons = NativeMethods.FindWindowEx(container, IntPtr.Zero, "MSTaskListWClass", null);
            var first = GetBounds((HWND)start);
            if (buttons == IntPtr.Zero || first == null)
                return null;
            // An empty task list on a secondary display can have zero width.
            return GetBounds((HWND)buttons) is { } rest ? Rect.Union(first.Value, rest) : first;
        }

        private static Rect? GetBounds(HWND handle)
        {
            if (handle.IsNull || !PInvoke.GetWindowRect(handle, out var r))
                return null;

            int width = r.right - r.left;
            int height = r.bottom - r.top;
            return width > 0 && height > 0 ? new Rect(r.left, r.top, width, height) : null;
        }

        private static CacheRequest CreateChildBoundsRequest()
        {
            var request = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
            request.Add(AutomationElement.BoundingRectangleProperty);
            request.Add(AutomationElement.AutomationIdProperty);
            return request;
        }

        private static PropertyCondition ById(string automationId) =>
            new(AutomationElement.AutomationIdProperty, automationId);
    }
}
