using Microsoft.UI.Xaml;
using WinDouYin.Service;
using WinDouYin.ViewModels;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WinDouYin
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        private Window? _window;

        /// <summary>全应用共享的设置视图模型单例，页面一律从这里取，不得自建。</summary>
        public SettingsViewModel ViewModel { get; private set; } = null!;

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            InitializeComponent();
            ViewModel = new SettingsViewModel(new ConfigService());
            TrackDisposedThrows();
        }

        /// <summary>
        /// 崩溃取证钩子（拿掉之前先确认往回切不崩了）。
        /// 换台崩的退出码是 0xC000027B——WinRT 存根异常，由框架在别人的线程上生成，
        /// UnhandledException、try/catch、VS 的异常设置全都拦不到它，只能看到进程没了。
        /// 但它内部裹着的那个托管异常（本机 WER 签名实测 0x80000013 = ObjectDisposedException）
        /// 是先在托管侧抛出、再被裹进去的：FirstChanceException 正好处在"刚抛出、还没被裹"的那一刻，
        /// 于是能把类型名、ObjectName 和完整托管栈打出来，直接指认是谁被提前释放了。
        /// </summary>
        private static void TrackDisposedThrows()
        {
            AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
            {
                if (e.Exception is ObjectDisposedException)
                {
                    System.Diagnostics.Debug.WriteLine("[ObjectDisposed] " + e.Exception);
                }
            };
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            // 先装载设置， MainWindow 要用它决定起始页面
            await ViewModel.InitializeAsync();

            _window = new MainWindow();
            _window.Activate();
        }
    }
}
