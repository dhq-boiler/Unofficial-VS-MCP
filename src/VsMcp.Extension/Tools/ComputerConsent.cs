using System;
using System.Diagnostics;
using System.Windows.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace VsMcp.Extension.Tools
{
    internal sealed class ComputerConsent : IVsInfoBarUIEvents
    {
        private const string ApproveLabel = "1 回だけ許可";
        private const string DenyLabel = "拒否";
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);
        private static readonly TimeSpan ApprovalTimeout = TimeSpan.FromSeconds(30);

        private readonly Stopwatch _elapsed = new Stopwatch();
        private string _state = "none";
        private string _key;
        private IVsInfoBarUIElement _infoBar;
        private uint? _eventCookie;
        private DispatcherTimer _requestTimer;

        internal string State
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                ExpireIfDue();
                return _state;
            }
        }

        internal string Request(string key, string description)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var state = State;
            if (state != "none")
                return string.Equals(_key, key, StringComparison.Ordinal) ? state : "denied";

            if (string.IsNullOrEmpty(key) || string.IsNullOrWhiteSpace(description))
                return "denied";

            _key = key;
            _state = "pending";
            _elapsed.Restart();

            try
            {
                if (!TryShowInfoBar(description))
                    SetUnavailable();
            }
            catch (Exception)
            {
                SetUnavailable();
            }

            return State;
        }

        internal bool TryConsume(string key)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (State != "approved" || !string.Equals(_key, key, StringComparison.Ordinal))
                return false;

            _state = "consumed";
            return true;
        }

        internal void Close()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _state = "denied";
            _key = null;
            ReleaseInfoBar();
        }

        void IVsInfoBarUIEvents.OnActionItemClicked(
            IVsInfoBarUIElement infoBarUIElement, IVsInfoBarActionItem actionItem)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (State != "pending" || !ReferenceEquals(_infoBar, infoBarUIElement))
                return;

            switch (actionItem.Text)
            {
                case ApproveLabel:
                    _elapsed.Restart();
                    _state = "approved";
                    break;
                case DenyLabel:
                    _state = "denied";
                    break;
                default:
                    return;
            }

            ReleaseInfoBar();
        }

        void IVsInfoBarUIEvents.OnClosed(IVsInfoBarUIElement infoBarUIElement)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_state != "pending" || !ReferenceEquals(_infoBar, infoBarUIElement))
                return;

            _state = _elapsed.Elapsed >= RequestTimeout ? "expired" : "denied";
            ReleaseInfoBar(alreadyClosed: true);
        }

        private bool TryShowInfoBar(string description)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var shell = Package.GetGlobalService(typeof(SVsShell)) as IVsShell;
            var factory = Package.GetGlobalService(typeof(SVsInfoBarUIFactory)) as IVsInfoBarUIFactory;
            if (shell == null || factory == null ||
                ErrorHandler.Failed(shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out var host)) ||
                !(host is IVsInfoBarHost infoBarHost))
                return false;

            var textSpans = new IVsInfoBarTextSpan[]
            {
                new InfoBarTextSpan(
                    $"コンピューター操作の許可要求　{description}　許可後は 30 秒以内に対象ウィンドウを手動で前面に戻してください。")
            };
            var actionItems = new IVsInfoBarActionItem[]
            {
                new InfoBarButton(ApproveLabel),
                new InfoBarButton(DenyLabel)
            };
            var model = new InfoBarModel(textSpans, actionItems, KnownMonikers.StatusInformation, isCloseButtonVisible: true);
            _infoBar = factory.CreateInfoBar(model);
            if (_infoBar == null || ErrorHandler.Failed(_infoBar.Advise(this, out var cookie)))
                return false;

            _eventCookie = cookie;
            _requestTimer = new DispatcherTimer { Interval = RequestTimeout };
            _requestTimer.Tick += OnRequestTimerTick;
            _requestTimer.Start();
            infoBarHost.AddInfoBar(_infoBar);
            return true;
        }

        private void OnRequestTimerTick(object sender, EventArgs e)
        {
            ExpireIfDue();
        }

        private void ExpireIfDue()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if ((_state == "pending" && _elapsed.Elapsed >= RequestTimeout) ||
                (_state == "approved" && _elapsed.Elapsed >= ApprovalTimeout))
            {
                _state = "expired";
                ReleaseInfoBar();
            }
        }

        private void SetUnavailable()
        {
            _state = "unavailable";
            ReleaseInfoBar();
        }

        private void ReleaseInfoBar(bool alreadyClosed = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_requestTimer != null)
            {
                _requestTimer.Stop();
                _requestTimer.Tick -= OnRequestTimerTick;
                _requestTimer = null;
            }

            var infoBar = _infoBar;
            var cookie = _eventCookie;
            _infoBar = null;
            _eventCookie = null;
            if (infoBar == null)
                return;

            if (cookie.HasValue)
            {
                try { infoBar.Unadvise(cookie.Value); }
                catch (Exception) { }
            }

            if (!alreadyClosed)
            {
                try { infoBar.Close(); }
                catch (Exception) { }
            }
        }
    }
}
