using System;
using Android.App;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Anna.Android.Services;

namespace Anna.Android
{
    [Activity(Label = "Image", ScreenOrientation = ScreenOrientation.Portrait, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
    public sealed class ImageViewerActivity : Activity
    {
        private ZoomableImageView? _imageView;
        private TextView? _hintView;

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            var url = Intent?.GetStringExtra("image_url");

            var root = new FrameLayout(this);
            root.SetBackgroundColor(Color.Black);

            _imageView = new ZoomableImageView(this)
            {
                Focusable = true
            };
            root.AddView(_imageView, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

            _hintView = new TextView(this)
            {
                Text = "[#/+]放大  [*/-]縮小  [0]還原  [方向鍵]平移  [返回]關閉",
                TextSize = 11f,
                Gravity = GravityFlags.Center
            };
            _hintView.SetTextColor(Color.White);
            _hintView.SetBackgroundColor(Color.Argb(150, 0, 0, 0));
            _hintView.SetPadding(16, 10, 16, 10);
            var hintLp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                Gravity = GravityFlags.Bottom
            };
            root.AddView(_hintView, hintLp);

            SetContentView(root);
            _imageView.ScaleChanged += scale =>
            {
                if (_hintView != null)
                {
                    _hintView.Text = $"縮放 {scale:F1}x  |  [#/+]放大 [*/-]縮小 [0]還原 [方向鍵]移動";
                }
            };

            AndroidAppServices.Current.ImageLoader.LoadInto(_imageView, url, 1080);
        }

        public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
        {
            if (_imageView != null)
            {
                switch (keyCode)
                {
                    case Keycode.Pound:
                    case Keycode.Plus:
                    case Keycode.VolumeUp:
                    case Keycode.Num3:
                        _imageView.StepZoom(1.35f);
                        return true;
                    case Keycode.Star:
                    case Keycode.Minus:
                    case Keycode.VolumeDown:
                    case Keycode.Num1:
                        _imageView.StepZoom(1f / 1.35f);
                        return true;
                    case Keycode.Num0:
                        _imageView.ResetZoom();
                        return true;
                    case Keycode.DpadLeft:
                        _imageView.PanBy(80f, 0f);
                        return true;
                    case Keycode.DpadRight:
                        _imageView.PanBy(-80f, 0f);
                        return true;
                    case Keycode.DpadUp:
                        _imageView.PanBy(0f, 80f);
                        return true;
                    case Keycode.DpadDown:
                        _imageView.PanBy(0f, -80f);
                        return true;
                    case Keycode.DpadCenter:
                    case Keycode.Enter:
                        if (_imageView.CurrentScale > 1.05f)
                        {
                            _imageView.ResetZoom();
                        }
                        else
                        {
                            _imageView.StepZoom(2.2f);
                        }
                        return true;
                }
            }

            if (keyCode == Keycode.Back)
            {
                Finish();
                return true;
            }
            return base.OnKeyDown(keyCode, e);
        }

        private sealed class ZoomableImageView : ImageView
        {
            private readonly Matrix _matrix = new Matrix();
            private readonly float[] _vals = new float[9];
            private readonly ScaleGestureDetector _scaleDetector;
            private float _minScale = 1f;
            private float _lastX;
            private float _lastY;
            private bool _isDragging;

            public ZoomableImageView(global::Android.Content.Context context) : base(context)
            {
                SetScaleType(ScaleType.Matrix);
                _scaleDetector = new ScaleGestureDetector(context, new ScaleListener(this));
            }

            public event Action<float>? ScaleChanged;

            public float CurrentScale
            {
                get
                {
                    _matrix.GetValues(_vals);
                    return _minScale > 0f ? _vals[Matrix.MscaleX] / _minScale : 1f;
                }
            }

            public void StepZoom(float factor)
            {
                var next = Math.Clamp(CurrentScale * factor, 1f, 5f);
                ApplyRelativeScale(next / Math.Max(0.01f, CurrentScale), Width / 2f, Height / 2f);
            }

            public void ResetZoom()
            {
                FitToView();
                ScaleChanged?.Invoke(1f);
            }

            public void PanBy(float dx, float dy)
            {
                if (CurrentScale <= 1.02f) return;
                _matrix.PostTranslate(dx, dy);
                ClampTranslation();
                ImageMatrix = _matrix;
            }

            protected override void OnLayout(bool changed, int left, int top, int right, int bottom)
            {
                base.OnLayout(changed, left, top, right, bottom);
                if (changed || CurrentScale <= 1.01f)
                {
                    FitToView();
                }
            }

            public override void SetImageDrawable(global::Android.Graphics.Drawables.Drawable? drawable)
            {
                base.SetImageDrawable(drawable);
                Post(FitToView);
            }

            public override bool OnTouchEvent(MotionEvent? e)
            {
                if (e == null) return false;
                _scaleDetector.OnTouchEvent(e);
                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        _lastX = e.GetX();
                        _lastY = e.GetY();
                        _isDragging = true;
                        break;
                    case MotionEventActions.Move:
                        if (_isDragging && !_scaleDetector.IsInProgress && CurrentScale > 1.02f)
                        {
                            PanBy(e.GetX() - _lastX, e.GetY() - _lastY);
                            _lastX = e.GetX();
                            _lastY = e.GetY();
                        }
                        break;
                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        _isDragging = false;
                        break;
                }
                return true;
            }

            private void FitToView()
            {
                var d = Drawable;
                if (d == null || Width <= 0 || Height <= 0) return;
                var dw = d.IntrinsicWidth;
                var dh = d.IntrinsicHeight;
                if (dw <= 0 || dh <= 0) return;

                _minScale = Math.Min((float)Width / dw, (float)Height / dh);
                var dx = (Width - dw * _minScale) / 2f;
                var dy = (Height - dh * _minScale) / 2f;
                _matrix.Reset();
                _matrix.PostScale(_minScale, _minScale);
                _matrix.PostTranslate(dx, dy);
                ImageMatrix = _matrix;
            }

            private void ApplyRelativeScale(float delta, float px, float py)
            {
                if (Drawable == null) return;
                var targetRel = Math.Clamp(CurrentScale * delta, 1f, 5f);
                var effective = targetRel / Math.Max(0.01f, CurrentScale);
                _matrix.PostScale(effective, effective, px, py);
                ClampTranslation();
                ImageMatrix = _matrix;
                ScaleChanged?.Invoke(CurrentScale);
            }

            private void ClampTranslation()
            {
                var d = Drawable;
                if (d == null) return;
                _matrix.GetValues(_vals);
                var scale = _vals[Matrix.MscaleX];
                var contentW = d.IntrinsicWidth * scale;
                var contentH = d.IntrinsicHeight * scale;
                var tx = _vals[Matrix.MtransX];
                var ty = _vals[Matrix.MtransY];

                var fixX = contentW <= Width
                    ? (Width - contentW) / 2f - tx
                    : Math.Clamp(tx, Width - contentW, 0f) - tx;
                var fixY = contentH <= Height
                    ? (Height - contentH) / 2f - ty
                    : Math.Clamp(ty, Height - contentH, 0f) - ty;
                _matrix.PostTranslate(fixX, fixY);
            }

            private sealed class ScaleListener : ScaleGestureDetector.SimpleOnScaleGestureListener
            {
                private readonly ZoomableImageView _owner;
                public ScaleListener(ZoomableImageView owner) => _owner = owner;

                public override bool OnScale(ScaleGestureDetector? detector)
                {
                    if (detector == null) return false;
                    _owner.ApplyRelativeScale(detector.ScaleFactor, detector.FocusX, detector.FocusY);
                    return true;
                }
            }
        }
    }
}
