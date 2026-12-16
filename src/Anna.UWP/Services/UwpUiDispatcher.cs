using System;
using Windows.ApplicationModel.Core;
using Windows.UI.Core;
using Anna.Core.Abstractions;

namespace Anna.UWP.Services
{
    public sealed class UwpUiDispatcher : IUiDispatcher
    {
        public bool HasThreadAccess
        {
            get
            {
                try
                {
                    return CoreApplication.MainView.Dispatcher.HasThreadAccess;
                }
                catch
                {
                    return false;
                }
            }
        }

        public void Post(Action action)
        {
            if (action == null) return;
            try
            {
                var dispatcher = CoreApplication.MainView.Dispatcher;
                if (dispatcher.HasThreadAccess)
                {
                    action();
                }
                else
                {
                    var _ = dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action());
                }
            }
            catch
            {
                action();
            }
        }
    }
}
