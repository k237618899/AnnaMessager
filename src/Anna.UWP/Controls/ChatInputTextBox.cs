using System;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace Anna.UWP.Controls
{
    public sealed class ChatInputTextBox : TextBox
    {
        public bool EnterToSend { get; set; } = true;

        public event EventHandler SendRequested;

        protected override void OnKeyDown(KeyRoutedEventArgs e)
        {
            if (e != null && e.Key == VirtualKey.Enter)
            {
                var core = Window.Current?.CoreWindow;
                var ctrlDown = core != null && (core.GetKeyState(VirtualKey.Control) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
                var shiftDown = core != null && (core.GetKeyState(VirtualKey.Shift) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;

                var shouldSend = EnterToSend ? (!ctrlDown && !shiftDown) : ctrlDown;
                if (shouldSend)
                {
                    e.Handled = true;
                    SendRequested?.Invoke(this, EventArgs.Empty);
                    return;
                }
            }

            base.OnKeyDown(e);
        }
    }
}
