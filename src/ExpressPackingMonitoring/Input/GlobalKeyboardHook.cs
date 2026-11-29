using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace ExpressPackingMonitoring.Input
{
    internal interface IGlobalKeyboardHook : IDisposable
    {
        event Action<string>? BarcodeScanned;

        void ConfigureAutoSubmit(
            bool enabled,
            int minLength,
            int quietMs,
            int maxAverageIntervalMs,
            int maxKeyIntervalMs,
            Func<string, bool>? isCandidate);

        void Start();
        void Stop();
    }

    /// <summary>
    /// 全局键盘钩子：即使程序不在前台也能接收扫码枪的输入。
    /// 扫码枪特征：在极短时间内连续输入字符，最后以 Enter 结尾。
    /// </summary>
    public class GlobalKeyboardHook : IGlobalKeyboardHook
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const uint VK_RETURN = 0x0D;
        private const uint VK_PACKET = 0xE7;

        // 扫码枪判定：两次按键间隔不超过此毫秒数视为连续输入
        private const int MaxKeyIntervalMs = 100;
        private IntPtr _hookId = IntPtr.Zero;
        private readonly LowLevelKeyboardProc _hookProc;
        private readonly StringBuilder _buffer = new();
        private readonly List<double> _keyIntervalsMs = new();
        private readonly DispatcherTimer _autoSubmitTimer;
        private DateTime _lastKeyTime = DateTime.MinValue;
        private readonly Dispatcher _dispatcher;
        private bool _isDisposed;
        private bool _enableAutoSubmit = true;
        private int _autoSubmitMinLength = 6;
        private int _autoSubmitQuietMs = 220;
        private int _autoSubmitMaxAverageIntervalMs = 30;
        private int _autoSubmitMaxKeyIntervalMs = 50;
        private Func<string, bool>? _isAutoSubmitCandidate;

        public event Action<string>? BarcodeScanned;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            internal uint VirtualKey;
            internal uint ScanCode;
            internal uint Flags;
            internal uint Time;
            internal UIntPtr ExtraInfo;
        }

        public GlobalKeyboardHook()
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            _hookProc = HookCallback;
            _autoSubmitTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
            _autoSubmitTimer.Tick += (_, __) => TryAutoSubmitAfterQuiet();
        }

        public void ConfigureAutoSubmit(
            bool enabled,
            int minLength,
            int quietMs,
            int maxAverageIntervalMs,
            int maxKeyIntervalMs,
            Func<string, bool>? isCandidate)
        {
            _enableAutoSubmit = enabled;
            _autoSubmitMinLength = Math.Clamp(minLength, 4, 30);
            _autoSubmitQuietMs = Math.Clamp(quietMs, 120, 600);
            _autoSubmitMaxAverageIntervalMs = Math.Clamp(maxAverageIntervalMs, 10, 100);
            _autoSubmitMaxKeyIntervalMs = Math.Clamp(maxKeyIntervalMs, 20, 150);
            _isAutoSubmitCandidate = isCandidate;
            _autoSubmitTimer.Interval = TimeSpan.FromMilliseconds(_autoSubmitQuietMs);

            if (!_enableAutoSubmit)
                _autoSubmitTimer.Stop();
        }

        public void Start()
        {
            if (_hookId != IntPtr.Zero) return;
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(curModule!.ModuleName!), 0);
            Debug.WriteLine($"[GlobalKeyHook] Started, hookId={_hookId}");
        }

        public void Stop()
        {
            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
                _autoSubmitTimer.Stop();
                ClearBuffer();
                Debug.WriteLine("[GlobalKeyHook] Stopped");
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && wParam == (IntPtr)WM_KEYDOWN)
            {
                // 如果当前程序窗口在前台，不拦截（让正常的 TextBox 处理）
                if (IsOwnWindowForeground())
                {
                    _autoSubmitTimer.Stop();
                    ClearBuffer();
                    return CallNextHookEx(_hookId, nCode, wParam, lParam);
                }

                KbdLlHookStruct keyboard = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                var now = DateTime.Now;
                double elapsed = _lastKeyTime == DateTime.MinValue
                    ? 0
                    : (now - _lastKeyTime).TotalMilliseconds;
                _lastKeyTime = now;

                // 如果间隔太久，清空缓冲区（不是连续扫码输入）
                if (elapsed > GetSequenceBreakMs() && _buffer.Length > 0)
                {
                    ClearBuffer();
                }

                if (keyboard.VirtualKey == VK_RETURN)
                {
                    SubmitBufferByEnter();
                }
                else
                {
                    if (TryDecodeKey(keyboard.VirtualKey, keyboard.ScanCode, out char ch))
                    {
                        bool hasBufferedChars = _buffer.Length > 0;
                        _buffer.Append(ch);
                        if (hasBufferedChars && elapsed > 0)
                            _keyIntervalsMs.Add(elapsed);
                        ScheduleAutoSubmitCheck();
                    }
                }
            }

            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private double GetSequenceBreakMs()
        {
            return Math.Max(MaxKeyIntervalMs, _autoSubmitMaxKeyIntervalMs);
        }

        private void SubmitBufferByEnter()
        {
            _autoSubmitTimer.Stop();
            string input = _buffer.ToString().Trim();
            ClearBuffer();
            if (input.Length >= _autoSubmitMinLength)
            {
                Debug.WriteLine($"[GlobalKeyHook] Barcode captured by Enter: {input}");
                _dispatcher.BeginInvoke(() => BarcodeScanned?.Invoke(input));
            }
        }

        private void ScheduleAutoSubmitCheck()
        {
            if (!_enableAutoSubmit) return;

            _autoSubmitTimer.Stop();
            _autoSubmitTimer.Interval = TimeSpan.FromMilliseconds(_autoSubmitQuietMs);
            _autoSubmitTimer.Start();
        }

        private void TryAutoSubmitAfterQuiet()
        {
            _autoSubmitTimer.Stop();
            if (!_enableAutoSubmit || _buffer.Length < _autoSubmitMinLength)
                return;

            if ((DateTime.Now - _lastKeyTime).TotalMilliseconds < _autoSubmitQuietMs)
            {
                ScheduleAutoSubmitCheck();
                return;
            }

            string input = _buffer.ToString().Trim();
            if (input.Length < _autoSubmitMinLength)
                return;

            if (_isAutoSubmitCandidate?.Invoke(input) != true)
                return;

            if (!ScannerAutoSubmitPolicy.IsFastSequence(
                    _keyIntervalsMs,
                    input.Length,
                    _autoSubmitMaxAverageIntervalMs,
                    _autoSubmitMaxKeyIntervalMs))
                return;

            ClearBuffer();
            Debug.WriteLine($"[GlobalKeyHook] Barcode auto submitted after quiet: {input}");
            BarcodeScanned?.Invoke(input);
        }

        private void ClearBuffer()
        {
            _buffer.Clear();
            _keyIntervalsMs.Clear();
        }

        private bool IsOwnWindowForeground()
        {
            var foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero) return false;
            GetWindowThreadProcessId(foreground, out uint foregroundPid);
            return foregroundPid == (uint)Environment.ProcessId;
        }

        internal static bool TryDecodeKey(uint virtualKey, uint scanCode, out char character)
        {
            // KEYEVENTF_UNICODE 输入的扫码枪会发送 VK_PACKET，真实字符在 scanCode 中。
            // 中文 SKU 必须走这里，不能只按普通虚拟键码映射。
            if (virtualKey == VK_PACKET && scanCode is > 0 and <= char.MaxValue)
            {
                character = (char)scanCode;
                return true;
            }

            // 数字 0-9
            if (virtualKey >= 0x30 && virtualKey <= 0x39)
            {
                character = (char)virtualKey;
                return true;
            }

            // 字母 A-Z（统一大写，扫码枪通常输出大写）
            if (virtualKey >= 0x41 && virtualKey <= 0x5A)
            {
                character = (char)virtualKey;
                return true;
            }

            // 小键盘数字 0-9
            if (virtualKey >= 0x60 && virtualKey <= 0x69)
            {
                character = (char)('0' + (virtualKey - 0x60));
                return true;
            }

            // 常见分隔符
            character = virtualKey switch
            {
                0xBD => '-',  // OEM Minus
                0xBB => '=',  // OEM Plus (=)
                0xBC => ',',  // OEM Comma
                0xBE => '.',  // OEM Period
                0xBF => '/',  // OEM /
                0xBA => ';',  // OEM ;
                0xDE => '\'', // OEM '
                0xDB => '[',  // OEM [
                0xDD => ']',  // OEM ]
                0xDC => '\\', // OEM \
                _ => '\0'
            };
            return character != '\0';
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            Stop();
            _autoSubmitTimer.Stop();
        }
    }
}
