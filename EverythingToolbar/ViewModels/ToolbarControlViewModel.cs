using System;
using CommunityToolkit.Mvvm.Messaging;
using EverythingToolbar.Controls;

namespace EverythingToolbar.ViewModels
{
    public sealed class ToolbarControlViewModel
    {
        private readonly SearchWindowController _controller;

        public ToolbarControlViewModel(SearchWindowController controller)
        {
            _controller = controller;
        }

        // Forwarded so the control depends only on this view-model, not on SearchWindowController directly.
        public event EventHandler Hiding
        {
            add => _controller.Hiding += value;
            remove => _controller.Hiding -= value;
        }

        public void Register(ToolbarControl toolbar) => _controller.RegisterToolbar(toolbar);

        public void Unregister(ToolbarControl toolbar) => _controller.UnregisterToolbar(toolbar);

        public bool IsActive(ToolbarControl toolbar) => _controller.ActiveToolbar == toolbar;

        public void UpdateIconMode(ToolbarControl toolbar)
        {
            if (IsActive(toolbar))
                _controller.SetIconMode(toolbar.IsIconOnly);
        }

        public void Open(ToolbarControl toolbar, bool toggle = false) => _controller.OpenFromToolbar(toolbar, toggle);

        // The genuinely cross-assembly deskband focus signal (the one surviving message).
        public void NotifyToolbarFocusChanged(bool isFocused) =>
            WeakReferenceMessenger.Default.Send(new ToolbarFocusChanged(isFocused));
    }
}
