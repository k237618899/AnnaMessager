using System;
using Android.OS;
using Anna.Core.Abstractions;

namespace Anna.Android.Services
{
    public sealed class AndroidUiDispatcher : IUiDispatcher
    {
        private readonly Handler _handler = new Handler(Looper.MainLooper!);

        public bool HasThreadAccess => Looper.MyLooper() == Looper.MainLooper;

        public void Post(Action action)
        {
            if (action == null) return;
            if (HasThreadAccess)
            {
                action();
            }
            else
            {
                _handler.Post(action);
            }
        }
    }
}
