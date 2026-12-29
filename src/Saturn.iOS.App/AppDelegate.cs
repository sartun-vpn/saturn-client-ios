using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoreAnimation;
using CoreFoundation;
using CoreGraphics;
using Foundation;
using NetworkExtension;
using Security;
using Saturn.AppLogic;
using Saturn.Core.Models;
using Saturn.Core.Platform;
using Saturn.Core.State;
using Saturn.Core.Toml;
using Saturn.Core.Utils;
using Saturn.Platform.iOS;
using Saturn.Presentation;
using Saturn.Presentation.Services;
using Saturn.Presentation.ViewModels;
using UIKit;

namespace Saturn.iOS.App;

public static class Application
{
    public static void Main(string[] args) => UIApplication.Main(args, null, typeof(AppDelegate));
}

[Register("AppDelegate")]
public sealed class AppDelegate : UIApplicationDelegate
{
    public override UIWindow? Window { get; set; }
    private MainViewModel? _main;
    private NetworkExtensionBridge? _bridge;

    public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
    {
        Window = new UIWindow(UIScreen.MainScreen.Bounds);
        (_main, _bridge) = CreateMainViewModel();

        var tabs = new UITabBarController();
        tabs.TabBar.TintColor = UIColor.FromRGB(91, 141, 239);
        tabs.TabBar.UnselectedItemTintColor = UIColor.FromRGB(118, 136, 166);
        tabs.ViewControllers =
        [
            new HomeViewController(_main) { TabBarItem = MakeSaturnTab(0, UiContract.GetSection("dashboard").Title) },
            new ServersViewController(_main) { TabBarItem = MakeIconTab("globe", 1, UiContract.GetSection("servers").Title) },
            new RoutingViewController(_main) { TabBarItem = MakeIconTab("arrow.triangle.branch", 2, UiContract.GetSection("routing").Title) },
            new LogsViewController(_main) { TabBarItem = MakeIconTab("text.alignleft", 3, UiContract.GetSection("logs").Title) },
            new SettingsViewController(_main) { TabBarItem = MakeIconTab("gearshape.fill", 4, UiContract.GetSection("settings").Title) },
        ];

        Window.RootViewController = tabs;
        Window.MakeKeyAndVisible();

        if (launchOptions?.ObjectForKey(UIApplication.LaunchOptionsUrlKey) is NSUrl launchUrl &&
            launchUrl.AbsoluteString is { } rawUrl &&
            rawUrl.StartsWith("saturn://", StringComparison.OrdinalIgnoreCase))
        {
            _ = HandleInviteAsync(rawUrl);
        }

        return true;
    }

    public override void WillTerminate(UIApplication application)
    {
        _bridge?.Dispose();
        _bridge = null;
        _main?.Dispose();
        _main = null;
        base.WillTerminate(application);
    }

    private static UITabBarItem MakeSaturnTab(int tag, string accessibilityLabel)
    {
        var renderer = new UIGraphicsImageRenderer(new CGSize(24, 24));
        var img = renderer.CreateImage(ctx =>
        {
            var g = ctx.CGContext;
            g.TranslateCTM(12, 12);
            g.RotateCTM((nfloat)(-26.0 * Math.PI / 180.0));
            g.SetFillColor(UIColor.Black.CGColor);
            g.FillEllipseInRect(new CGRect(-5.2, -5.2, 10.4, 10.4));
            g.SetStrokeColor(UIColor.Black.CGColor);
            g.SetLineWidth(1.6f);
            g.StrokeEllipseInRect(new CGRect(-10.2, -2.9, 20.4, 5.8));
        }).ImageWithRenderingMode(UIImageRenderingMode.AlwaysTemplate);
        return new UITabBarItem(null, img, tag)
        {
            AccessibilityLabel = accessibilityLabel,
            ImageInsets = new UIEdgeInsets(6, 0, -6, 0),
        };
    }

    private static UITabBarItem MakeIconTab(string sfSymbol, int tag, string accessibilityLabel)
    {
        var item = new UITabBarItem(null, UIImage.GetSystemImage(sfSymbol), tag)
        {
            AccessibilityLabel = accessibilityLabel,
            ImageInsets = new UIEdgeInsets(6, 0, -6, 0),
        };
        return item;
    }

    public override bool OpenUrl(UIApplication app, NSUrl url, NSDictionary options)
    {
        var text = url.AbsoluteString;
        if (_main != null && !string.IsNullOrWhiteSpace(text) &&
            text.StartsWith("saturn://", StringComparison.OrdinalIgnoreCase))
        {
            _ = HandleInviteAsync(text);
            return true;
        }
        return false;
    }

    private async Task HandleInviteAsync(string text)
    {
        try
        {
            var result = await _main!.Connection.Invites.HandleAsync(text.Trim());
            InvokeOnMainThread(() =>
            {
                _main.Servers.Reload();
                _main.Dashboard.NotifyProfileChanged();
                if (!result.ProfileSaved) return;
                _main.Navigate("dashboard");
                if (Window?.RootViewController is UITabBarController tabs) tabs.SelectedIndex = 0;
            });
            if (!result.ProfileSaved)
            {
                new iOSDialogService().Info("Import error", Humanize.FriendlyError(result.Error ?? result.Message));
            }
            else if (result.Revoked)
            {
                new iOSDialogService().Info("Subscription revoked",
                    "The profile was kept, but the invite link was revoked or is invalid.\n\n" + (result.Error ?? ""));
            }
            else if (result.Error != null)
            {
                new iOSDialogService().Info("Subscription failed to load",
                    "The profile was saved. Refresh the subscription later.\n\n" + result.Error);
            }
            else if (!string.IsNullOrWhiteSpace(result.Warning))
            {
                AppLog.Warn("deeplink", result.Warning);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("deeplink", "Import failed: " + ex.Message);
            new iOSDialogService().Info("Import error", Humanize.FriendlyError(ex.Message));
        }
    }

    private static (MainViewModel Main, NetworkExtensionBridge Bridge) CreateMainViewModel()
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var shared = NSFileManager.DefaultManager.GetContainerUrl(iOSAppPaths.AppGroupIdentifier)?.Path;
        var paths = iOSAppPaths.Create(docs, shared);
        paths.EnsureRoot();
        AppLog.Configure(paths);

        var simVaultPath = Path.Combine(paths.Root, ".sim-keychain.json");
        var state = new AppState(paths, new iOSSecretProtector(new IosKeychainBridge(simVaultPath)));
        var bridge = new NetworkExtensionBridge();
        var backend = new iOSVpnBackend(bridge);
        var dispatcher = new iOSUiDispatcher();
        var connection = new ConnectionController(state, backend, paths,
            new UnsupportedSystemProxy(), new iOSPrivilegeService(), new NetworkProbe(), dispatcher);
        bridge.ExternalStopRequested += () => _ = connection.DisconnectAsync();

        var services = new PresentationServices
        {
            State = state,
            Connection = connection,
            Paths = paths,
            Privileges = new iOSPrivilegeService(),
            NetworkProbe = new NetworkProbe(),
            EngineManager = new iOSEmbeddedEngineManager(),
            Startup = new iOSStartupService(),
            ProtocolRegistration = new iOSProtocolService(),
            Dispatcher = dispatcher,
            Dialogs = new iOSDialogService(),
            Clipboard = new iOSClipboardService(),
            Shell = new NullShellLauncher(),
            Theme = new NullThemeService(),
            Lifecycle = new iOSLifecycle(),
        };
        return (new MainViewModel(services), bridge);
    }

    internal static bool IsDarkTheme(MainViewModel main, UITraitCollection? traits) =>
        (AppTheme)main.Settings.ThemeIndex switch
        {
            AppTheme.Light => false,
            AppTheme.System => traits?.UserInterfaceStyle != UIUserInterfaceStyle.Light,
            _ => true,
        };
}

/// <summary>
/// Persistent iOS Keychain bridge.
/// Uses the entitlement's primary keychain-access-group (with Team ID prefix applied by iOS)
/// and avoids overwriting existing secrets on transient keychain errors.
/// For unsigned Simulator builds (missing keychain entitlements), persists to a Simulator-only vault file.
/// </summary>
internal sealed partial class IosKeychainBridge : IIosKeychainBridge
{
    private readonly string _simVaultPath;
    private readonly object _lock = new();

    public IosKeychainBridge(string simVaultPath) => _simVaultPath = simVaultPath;

    [GeneratedRegex("^[A-Z0-9]{10}\\.", RegexOptions.CultureInvariant)]
    private static partial Regex TeamIdPrefixRegex();

    private static bool IsSimulator =>
        NSProcessInfo.ProcessInfo.Environment[new NSString("SIMULATOR_UDID")] != null;

    public void Save(string service, string account, string accessGroup, string value)
    {
        lock (_lock)
        {
            var data = NSData.FromString(value, NSStringEncoding.UTF8)!;
            var preferredGroup = TeamIdPrefixRegex().IsMatch(accessGroup) ? accessGroup : null;
            var status = TryUpsert(service, account, preferredGroup, data);
            if (status == SecStatusCode.Success) return;

            if (status == SecStatusCode.MissingEntitlement && IsSimulator)
            {
                SaveSimulatorVault(service, account, accessGroup, value);
                return;
            }

            throw new InvalidOperationException($"Failed to save secret to iOS Keychain ({status}).");
        }
    }

    public string? Load(string service, string account, string accessGroup)
    {
        lock (_lock)
        {
            var hasTeamPrefix = TeamIdPrefixRegex().IsMatch(accessGroup);
            var primaryGroup = hasTeamPrefix ? accessGroup : null;

            var (val, status) = TryQuery(service, account, primaryGroup);
            if (status == SecStatusCode.Success) return val;

            if (!hasTeamPrefix && status == SecStatusCode.ItemNotFound)
            {
                var (legacyVal, legacyStatus) = TryQuery(service, account, accessGroup);
                if (legacyStatus == SecStatusCode.Success) return legacyVal;
            }

            if (status == SecStatusCode.ItemNotFound)
            {
                return IsSimulator ? LoadSimulatorVault(service, account, accessGroup) : null;
            }

            if (status == SecStatusCode.MissingEntitlement && IsSimulator)
            {
                return LoadSimulatorVault(service, account, accessGroup);
            }

            throw new InvalidOperationException($"Failed to load secret from iOS Keychain ({status}).");
        }
    }

    private static SecStatusCode TryUpsert(string service, string account, string? accessGroup, NSData data)
    {
        try
        {
            var query = new SecRecord(SecKind.GenericPassword)
            {
                Service = service,
                Account = account,
            };
            if (!string.IsNullOrEmpty(accessGroup)) query.AccessGroup = accessGroup;

            SecKeyChain.QueryAsData(query, false, out var status);
            if (status == SecStatusCode.Success)
            {
                var attrs = new SecRecord(SecKind.GenericPassword) { ValueData = data };
                return SecKeyChain.Update(query, attrs);
            }
            if (status != SecStatusCode.ItemNotFound)
            {
                return status;
            }

            query.ValueData = data;
            query.Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly;
            return SecKeyChain.Add(query);
        }
        catch
        {
            return SecStatusCode.InternalComponent;
        }
    }

    private static (string? Value, SecStatusCode Status) TryQuery(string service, string account, string? accessGroup)
    {
        try
        {
            var query = new SecRecord(SecKind.GenericPassword)
            {
                Service = service,
                Account = account,
            };
            if (!string.IsNullOrEmpty(accessGroup)) query.AccessGroup = accessGroup;

            var data = SecKeyChain.QueryAsData(query, false, out var status);
            if (status == SecStatusCode.Success && data != null)
                return (NSString.FromData(data, NSStringEncoding.UTF8)?.ToString(), SecStatusCode.Success);
            return (null, status);
        }
        catch
        {
            return (null, SecStatusCode.InternalComponent);
        }
    }

    private string? LoadSimulatorVault(string service, string account, string accessGroup)
    {
        try
        {
            if (!File.Exists(_simVaultPath)) return null;
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_simVaultPath));
            return map != null && map.TryGetValue($"{accessGroup}:{service}:{account}", out var val) ? val : null;
        }
        catch
        {
            return null;
        }
    }

    private void SaveSimulatorVault(string service, string account, string accessGroup, string value)
    {
        Dictionary<string, string> map = new();
        try
        {
            if (File.Exists(_simVaultPath))
                map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_simVaultPath)) ?? new();
        }
        catch
        {
            map = new();
        }
        map[$"{accessGroup}:{service}:{account}"] = value;
        AtomicFile.WriteAllText(_simVaultPath, JsonSerializer.Serialize(map));
    }
}

/// <summary>
/// Minimal icon-first Home screen with CADisplayLink-driven orbital arcs,
/// breathing halo, spring tap, haptics, and VoiceOver labels.
/// </summary>
public sealed class HomeViewController(MainViewModel main) : UIViewController
{
    private readonly UIButton _orb = new(UIButtonType.Custom);
    private readonly UIView _halo = new();
    private readonly UIButton _serverChip = new(UIButtonType.System);
    private readonly UILabel _statusTitle = new();
    private readonly UILabel _statusHint = new();
    private readonly UIButton _pasteButton = new(UIButtonType.System);
    private readonly CAShapeLayer _arc1 = new();
    private readonly CAShapeLayer _arc2 = new();
    private readonly CAShapeLayer _arc3 = new();
    private readonly UIImpactFeedbackGenerator _haptics = new(UIImpactFeedbackStyle.Medium);
    private CADisplayLink? _displayLink;
    private NSObject? _bgObserver;
    private NSObject? _fgObserver;
    private PropertyChangedEventHandler? _dashboardChanged;
    private PropertyChangedEventHandler? _settingsChanged;
    private double _angle;

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        ApplyTheme();

        _serverChip.TranslatesAutoresizingMaskIntoConstraints = false;
        _serverChip.Layer.CornerRadius = 20;
        _serverChip.SetTitleColor(UIColor.White, UIControlState.Normal);
        _serverChip.ContentEdgeInsets = new UIEdgeInsets(10, 18, 10, 18);
        _serverChip.AccessibilityLabel = "Select server";
        _serverChip.TouchUpInside += (_, _) => { if (TabBarController != null) TabBarController.SelectedIndex = 1; };
        View!.AddSubview(_serverChip);

        var stage = new UIView { TranslatesAutoresizingMaskIntoConstraints = false };
        View.AddSubview(stage);

        _halo.Frame = new CGRect(20, 20, 240, 240);
        _halo.Layer.CornerRadius = 120;
        _halo.BackgroundColor = UIColor.FromRGBA(91, 141, 239, 65);
        stage.AddSubview(_halo);

        ConfigureArc(_arc1, 140, 88, 3.0f, 0.36f);
        ConfigureArc(_arc2, 140, 102, 2.2f, 0.28f);
        ConfigureArc(_arc3, 140, 116, 1.5f, 0.20f);
        stage.Layer.AddSublayer(_arc1);
        stage.Layer.AddSublayer(_arc2);
        stage.Layer.AddSublayer(_arc3);

        _orb.Frame = new CGRect(72, 72, 136, 136);
        _orb.Layer.CornerRadius = 68;
        _orb.TitleLabel!.Font = UIFont.BoldSystemFontOfSize(44);
        _orb.SetTitleColor(UIColor.White, UIControlState.Normal);
        _orb.AccessibilityLabel = main.Dashboard.FriendlyConnectLabel;
        _orb.TouchUpInside += OnToggle;
        stage.AddSubview(_orb);

        _statusTitle.TranslatesAutoresizingMaskIntoConstraints = false;
        _statusTitle.Font = UIFont.BoldSystemFontOfSize(22);
        _statusTitle.TextAlignment = UITextAlignment.Center;
        View.AddSubview(_statusTitle);

        _statusHint.TranslatesAutoresizingMaskIntoConstraints = false;
        _statusHint.Font = UIFont.SystemFontOfSize(13);
        _statusHint.TextColor = UIColor.FromRGB(118, 136, 166);
        _statusHint.TextAlignment = UITextAlignment.Center;
        _statusHint.Lines = 2;
        View.AddSubview(_statusHint);

        _pasteButton.TranslatesAutoresizingMaskIntoConstraints = false;
        _pasteButton.SetTitle(UiContract.Texts.PasteLink, UIControlState.Normal);
        _pasteButton.SetTitleColor(UIColor.White, UIControlState.Normal);
        _pasteButton.BackgroundColor = UIColor.FromRGB(91, 141, 239);
        _pasteButton.Layer.CornerRadius = 22;
        _pasteButton.ContentEdgeInsets = new UIEdgeInsets(10, 22, 10, 22);
        _pasteButton.TouchUpInside += (_, _) => main.Servers.ImportClipboardCommand.Execute(null);
        View.AddSubview(_pasteButton);

        NSLayoutConstraint.ActivateConstraints([
            _serverChip.CenterXAnchor.ConstraintEqualTo(View.CenterXAnchor),
            _serverChip.TopAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TopAnchor, 28),
            stage.WidthAnchor.ConstraintEqualTo(280),
            stage.HeightAnchor.ConstraintEqualTo(280),
            stage.CenterXAnchor.ConstraintEqualTo(View.CenterXAnchor),
            stage.CenterYAnchor.ConstraintEqualTo(View.CenterYAnchor, -20),
            _statusTitle.TopAnchor.ConstraintEqualTo(stage.BottomAnchor, 4),
            _statusTitle.CenterXAnchor.ConstraintEqualTo(View.CenterXAnchor),
            _statusHint.TopAnchor.ConstraintEqualTo(_statusTitle.BottomAnchor, 6),
            _statusHint.LeadingAnchor.ConstraintEqualTo(View.LeadingAnchor, 28),
            _statusHint.TrailingAnchor.ConstraintEqualTo(View.TrailingAnchor, -28),
            _pasteButton.TopAnchor.ConstraintEqualTo(_statusHint.BottomAnchor, 16),
            _pasteButton.CenterXAnchor.ConstraintEqualTo(View.CenterXAnchor),
        ]);

        _dashboardChanged = (_, _) => InvokeOnMainThread(Refresh);
        _settingsChanged = (_, _) => InvokeOnMainThread(() =>
        {
            ApplyTheme();
            Refresh();
        });
        main.Dashboard.PropertyChanged += _dashboardChanged;
        main.Settings.PropertyChanged += _settingsChanged;
        StartAnimations();
        _bgObserver = NSNotificationCenter.DefaultCenter.AddObserver(UIApplication.DidEnterBackgroundNotification, _ =>
        {
            if (_displayLink != null) _displayLink.Paused = true;
        });
        _fgObserver = NSNotificationCenter.DefaultCenter.AddObserver(UIApplication.WillEnterForegroundNotification, _ =>
        {
            if (_displayLink != null) _displayLink.Paused = false;
        });
        Refresh();
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        ApplyTheme();
        Refresh();
        if (_displayLink != null) _displayLink.Paused = false;
    }

    public override void ViewWillDisappear(bool animated)
    {
        base.ViewWillDisappear(animated);
        if (_displayLink != null) _displayLink.Paused = true;
    }

    public override void TraitCollectionDidChange(UITraitCollection? previousTraitCollection)
    {
        base.TraitCollectionDidChange(previousTraitCollection);
        ApplyTheme();
        Refresh();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_dashboardChanged != null) main.Dashboard.PropertyChanged -= _dashboardChanged;
            if (_settingsChanged != null) main.Settings.PropertyChanged -= _settingsChanged;
            _dashboardChanged = null;
            _settingsChanged = null;
            _displayLink?.Invalidate();
            _displayLink?.Dispose();
            _displayLink = null;
            if (_bgObserver != null) NSNotificationCenter.DefaultCenter.RemoveObserver(_bgObserver);
            if (_fgObserver != null) NSNotificationCenter.DefaultCenter.RemoveObserver(_fgObserver);
            _bgObserver = null;
            _fgObserver = null;
        }
        base.Dispose(disposing);
    }

    private void ApplyTheme()
    {
        var dark = AppDelegate.IsDarkTheme(main, TraitCollection);
        View!.BackgroundColor = dark ? UIColor.FromRGB(8, 12, 21) : UIColor.FromRGB(238, 243, 251);
        _serverChip.BackgroundColor = dark ? UIColor.FromRGBA(20, 30, 51, 200) : UIColor.FromRGBA(255, 255, 255, 230);
        _serverChip.SetTitleColor(dark ? UIColor.White : UIColor.FromRGB(14, 25, 45), UIControlState.Normal);
    }

    private static void ConfigureArc(CAShapeLayer layer, nfloat center, nfloat radius, float width, float strokeEnd)
    {
        layer.Frame = new CGRect(0, 0, center * 2, center * 2);
        layer.FillColor = UIColor.Clear.CGColor;
        layer.LineWidth = width;
        layer.LineCap = CAShapeLayer.CapRound;
        layer.StrokeEnd = strokeEnd;
        layer.Path = UIBezierPath.FromArc(new CGPoint(center, center), radius, 0, (nfloat)(Math.PI * 2), true).CGPath;
    }

    private void StartAnimations()
    {
        var pulse = CABasicAnimation.FromKeyPath("transform.scale");
        pulse.From = NSNumber.FromFloat(0.92f);
        pulse.To = NSNumber.FromFloat(1.10f);
        pulse.Duration = 1.9;
        pulse.AutoReverses = true;
        pulse.RepeatCount = float.MaxValue;
        pulse.RemovedOnCompletion = false;
        pulse.TimingFunction = CAMediaTimingFunction.FromName(CAMediaTimingFunction.EaseInEaseOut);
        _halo.Layer.AddAnimation(pulse, "breath");

        _displayLink = CADisplayLink.Create(() =>
        {
            var dt = _displayLink != null && _displayLink.Timestamp > 0
                ? Math.Clamp(_displayLink.TargetTimestamp - _displayLink.Timestamp, 0.001, 0.033)
                : 1.0 / 60.0;
            var speed = main.Dashboard.IsBusy ? 5.1 : main.Dashboard.IsConnected ? 1.45 : 0.78;
            _angle = (_angle + speed * dt) % (Math.PI * 200);
            CATransaction.Begin();
            CATransaction.DisableActions = true;
            _arc1.Transform = CATransform3D.MakeRotation((nfloat)_angle, 0, 0, 1);
            _arc2.Transform = CATransform3D.MakeRotation((nfloat)(-_angle * 0.72), 0, 0, 1);
            _arc3.Transform = CATransform3D.MakeRotation((nfloat)(_angle * 0.45), 0, 0, 1);
            CATransaction.Commit();
        });
        _displayLink.AddToRunLoop(NSRunLoop.Main, NSRunLoopMode.Common);
    }

    private void OnToggle(object? sender, EventArgs e)
    {
        _haptics.ImpactOccurred();
        UIView.Animate(0.08, () => _orb.Transform = CGAffineTransform.MakeScale(0.95f, 0.95f), () =>
        {
            UIView.Animate(0.20, 0, UIViewAnimationOptions.CurveEaseOut,
                () => _orb.Transform = CGAffineTransform.MakeIdentity(), null);
        });
        if (!main.Dashboard.HasProfile)
        {
            if (TabBarController != null) TabBarController.SelectedIndex = 1;
            return;
        }
        main.Dashboard.ToggleConnectionCommand.Execute(null);
    }

    private void Refresh()
    {
        var d = main.Dashboard;
        var dark = AppDelegate.IsDarkTheme(main, TraitCollection);
        _serverChip.Hidden = !d.HasProfile;
        _serverChip.SetTitle($"{d.CurrentName}  ⌄", UIControlState.Normal);

        var (c1, c2, halo, symbol) = !d.HasProfile
            ? (UIColor.FromRGB(91, 141, 239), UIColor.FromRGB(139, 92, 246), UIColor.FromRGBA(91, 141, 239, 65), "+")
            : d.State switch
            {
                ConnectionState.Connected => (UIColor.FromRGB(16, 217, 155), UIColor.FromRGB(6, 182, 212), UIColor.FromRGBA(16, 217, 155, 78), "✓"),
                ConnectionState.Connecting or ConnectionState.Reconnecting => (UIColor.FromRGB(251, 191, 36), UIColor.FromRGB(245, 158, 11), UIColor.FromRGBA(251, 191, 36, 72), "↻"),
                ConnectionState.Error => (UIColor.FromRGB(251, 113, 133), UIColor.FromRGB(225, 29, 72), UIColor.FromRGBA(251, 113, 133, 72), "!"),
                _ => (UIColor.FromRGB(91, 141, 239), UIColor.FromRGB(139, 92, 246), UIColor.FromRGBA(91, 141, 239, 65), "⏻"),
            };

        _orb.SetTitle(symbol, UIControlState.Normal);
        _orb.AccessibilityLabel = d.FriendlyConnectLabel;
        UIView.Animate(0.32, 0, UIViewAnimationOptions.CurveEaseOut, () =>
        {
            _orb.BackgroundColor = c1;
            _halo.BackgroundColor = halo;
        }, null);
        CATransaction.Begin();
        CATransaction.AnimationDuration = 0.32;
        CATransaction.AnimationTimingFunction = CAMediaTimingFunction.FromName(CAMediaTimingFunction.EaseOut);
        _arc1.StrokeColor = c1.CGColor;
        _arc2.StrokeColor = c2.CGColor;
        _arc3.StrokeColor = c1.CGColor;
        CATransaction.Commit();
        _statusTitle.Text = d.HeroTitle;
        _statusTitle.TextColor = d.IsConnected || d.HasError
            ? c1
            : (dark ? UIColor.White : UIColor.FromRGB(14, 25, 45));
        _statusHint.Text = d.HeroHint;
        _pasteButton.Hidden = d.HasProfile;
    }
}

public sealed class ServersViewController(MainViewModel main) : UITableViewController
{
    private readonly UILabel _emptyLabel = new();
    private NotifyCollectionChangedEventHandler? _itemsChanged;
    private PropertyChangedEventHandler? _settingsChanged;

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        TableView.SeparatorStyle = UITableViewCellSeparatorStyle.None;

        var header = new UIView(new CGRect(0, 0, View!.Bounds.Width, 68));
        var pasteButton = new UIButton(UIButtonType.System)
        {
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        pasteButton.SetTitle(UiContract.Texts.PasteLink, UIControlState.Normal);
        pasteButton.SetTitleColor(UIColor.White, UIControlState.Normal);
        pasteButton.BackgroundColor = UIColor.FromRGB(91, 141, 239);
        pasteButton.Layer.CornerRadius = 20;
        pasteButton.ContentEdgeInsets = new UIEdgeInsets(9, 20, 9, 20);
        pasteButton.TouchUpInside += (_, _) => main.Servers.ImportClipboardCommand.Execute(null);
        header.AddSubview(pasteButton);
        NSLayoutConstraint.ActivateConstraints([
            pasteButton.CenterXAnchor.ConstraintEqualTo(header.CenterXAnchor),
            pasteButton.CenterYAnchor.ConstraintEqualTo(header.CenterYAnchor),
        ]);
        TableView.TableHeaderView = header;

        _emptyLabel.Text = UiContract.Texts.EmptyServers + "\n" + UiContract.Texts.EmptyServersHint;
        _emptyLabel.TextColor = UIColor.FromRGB(118, 136, 166);
        _emptyLabel.TextAlignment = UITextAlignment.Center;
        _emptyLabel.Lines = 0;
        TableView.BackgroundView = _emptyLabel;

        _itemsChanged = (_, _) => InvokeOnMainThread(() =>
        {
            _emptyLabel.Hidden = main.Servers.Items.Count > 0;
            TableView.ReloadData();
        });
        _settingsChanged = (_, _) => InvokeOnMainThread(ApplyTheme);
        main.Servers.Items.CollectionChanged += _itemsChanged;
        main.Settings.PropertyChanged += _settingsChanged;
        ApplyTheme();
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        ApplyTheme();
        _emptyLabel.Hidden = main.Servers.Items.Count > 0;
    }

    public override void TraitCollectionDidChange(UITraitCollection? previousTraitCollection)
    {
        base.TraitCollectionDidChange(previousTraitCollection);
        ApplyTheme();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_itemsChanged != null) main.Servers.Items.CollectionChanged -= _itemsChanged;
            if (_settingsChanged != null) main.Settings.PropertyChanged -= _settingsChanged;
            _itemsChanged = null;
            _settingsChanged = null;
        }
        base.Dispose(disposing);
    }

    private void ApplyTheme()
    {
        var dark = AppDelegate.IsDarkTheme(main, TraitCollection);
        TableView.BackgroundColor = dark ? UIColor.FromRGB(8, 12, 21) : UIColor.FromRGB(238, 243, 251);
        TableView.ReloadData();
    }

    public override nint RowsInSection(UITableView tableView, nint section) => main.Servers.Items.Count;

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
    {
        var cell = tableView.DequeueReusableCell("server") ?? new UITableViewCell(UITableViewCellStyle.Default, "server");
        var item = main.Servers.Items[indexPath.Row];
        var dark = AppDelegate.IsDarkTheme(main, TraitCollection);
        cell.BackgroundColor = UIColor.Clear;
        cell.TextLabel!.Text = item.HasPing ? $"{item.Name}   ● {item.PingText}" : item.Name;
        cell.TextLabel.TextColor = dark ? UIColor.White : UIColor.FromRGB(14, 25, 45);
        cell.Accessory = item.IsActive ? UITableViewCellAccessory.Checkmark : UITableViewCellAccessory.None;
        return cell;
    }

    public override void RowSelected(UITableView tableView, NSIndexPath indexPath)
    {
        tableView.DeselectRow(indexPath, true);
        if (indexPath.Row >= main.Servers.Items.Count) return;

        var item = main.Servers.Items[indexPath.Row];
        var active = main.Connection.CurrentProfile;
        var isLive = main.Connection.State is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Reconnecting;
        if (isLive && active != null && active.Id != item.Id)
        {
            var alert = UIAlertController.Create(
                "Switch server?",
                "The current connection will be restarted with the selected server.",
                UIAlertControllerStyle.Alert);
            alert.AddAction(UIAlertAction.Create("Cancel", UIAlertActionStyle.Cancel, _ => { }));
            alert.AddAction(UIAlertAction.Create("Switch", UIAlertActionStyle.Default, action =>
            {
                main.State.SelectProfile(item.Profile);
                main.Servers.UpdateActiveFlags();
                main.Dashboard.NotifyProfileChanged();
                main.Navigate("dashboard");
                if (TabBarController != null) TabBarController.SelectedIndex = 0;
                _ = main.Dashboard.ConnectProfileAsync(item.Profile);
            }));
            PresentViewController(alert, true, null);
            return;
        }

        main.Servers.Select(item);
        if (TabBarController != null) TabBarController.SelectedIndex = 0;
    }

    public override bool CanEditRow(UITableView tableView, NSIndexPath indexPath) => true;

    public override void CommitEditingStyle(UITableView tableView, UITableViewCellEditingStyle editingStyle, NSIndexPath indexPath)
    {
        if (editingStyle == UITableViewCellEditingStyle.Delete && indexPath.Row < main.Servers.Items.Count)
        {
            var item = main.Servers.Items[indexPath.Row];
            var alert = UIAlertController.Create(
                "Delete server?",
                $"\"{item.Name}\" will be deleted together with the saved connection parameters.",
                UIAlertControllerStyle.Alert);
            alert.AddAction(UIAlertAction.Create("Cancel", UIAlertActionStyle.Cancel, _ =>
            {
                tableView.SetEditing(false, true);
            }));
            alert.AddAction(UIAlertAction.Create("Delete", UIAlertActionStyle.Destructive, async _ =>
            {
                try
                {
                    if (item.Id == main.Connection.CurrentProfile?.Id &&
                        main.Connection.State is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Reconnecting)
                    {
                        await main.Connection.DisconnectAsync();
                    }
                    main.State.RemoveProfile(item.Profile);
                    main.Servers.Reload();
                    main.Dashboard.NotifyProfileChanged();
                }
                catch (Exception ex)
                {
                    AppLog.Error("ui", "Failed to delete server", ex);
                }
            }));
            PresentViewController(alert, true, null);
        }
    }
}

public sealed class SettingsViewController(MainViewModel main) : UIViewController
{
    private readonly UIScrollView _scroll = new() { TranslatesAutoresizingMaskIntoConstraints = false };
    private readonly UIButton _themeBtn = new(UIButtonType.System);
    private readonly UIButton _transportBtn = new(UIButtonType.System);
    private readonly UIButton _mtuBtn = new(UIButtonType.System);
    private readonly UIView _killRow = new();
    private readonly UILabel _killLabel = new();
    private readonly UISwitch _killSwitch = new();
    private readonly UIView _autoReconnectRow = new();
    private readonly UILabel _autoReconnectLabel = new();
    private readonly UISwitch _autoReconnectSwitch = new();
    private readonly UIView _stealthRow = new();
    private readonly UILabel _stealthLabel = new();
    private readonly UISwitch _stealthSwitch = new();
    private readonly UIView _ipv6Row = new();
    private readonly UILabel _ipv6Label = new();
    private readonly UISwitch _ipv6Switch = new();
    private readonly UILabel _engineLabel = new();
    private readonly UILabel _versionLabel = new();
    private PropertyChangedEventHandler? _settingsChanged;

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.AddSubview(_scroll);

        var stack = new UIStackView
        {
            Axis = UILayoutConstraintAxis.Vertical,
            Spacing = 12,
            Alignment = UIStackViewAlignment.Fill,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };

        ConfigureButton(_themeBtn, () =>
        {
            main.Settings.ThemeIndex = (main.Settings.ThemeIndex + 1) % 3;
            ApplyTheme();
        });
        ConfigureSwitchRow(_killRow, _killLabel, _killSwitch, "Kill switch", val =>
        {
            main.Settings.KillSwitch = val;
        });
        ConfigureSwitchRow(_autoReconnectRow, _autoReconnectLabel, _autoReconnectSwitch, "Auto reconnect", val =>
        {
            main.Settings.AutoReconnect = val;
        });
        ConfigureSwitchRow(_stealthRow, _stealthLabel, _stealthSwitch, "Stealth mode", val =>
        {
            main.Settings.StealthMode = val;
        });
        ConfigureButton(_transportBtn, ShowTransportPicker);
        ConfigureSwitchRow(_ipv6Row, _ipv6Label, _ipv6Switch, "Allow IPv6 in TUN", val =>
        {
            main.Settings.TunAllowIpv6 = val;
        });
        ConfigureButton(_mtuBtn, ShowMtuPrompt);

        _engineLabel.TextColor = UIColor.FromRGB(118, 136, 166);
        _engineLabel.TextAlignment = UITextAlignment.Center;
        _engineLabel.Font = UIFont.SystemFontOfSize(12);
        _engineLabel.Text = $"Engine: SaturnCore.xcframework {main.Settings.EngineVersion}";

        _versionLabel.TextColor = UIColor.FromRGB(118, 136, 166);
        _versionLabel.TextAlignment = UITextAlignment.Center;
        _versionLabel.Font = UIFont.SystemFontOfSize(12);
        _versionLabel.Text = main.Settings.Version;

        stack.AddArrangedSubview(_themeBtn);
        stack.AddArrangedSubview(_killRow);
        stack.AddArrangedSubview(_autoReconnectRow);
        stack.AddArrangedSubview(_stealthRow);
        stack.AddArrangedSubview(_transportBtn);
        stack.AddArrangedSubview(_ipv6Row);
        stack.AddArrangedSubview(_mtuBtn);
        stack.AddArrangedSubview(_engineLabel);
        stack.AddArrangedSubview(_versionLabel);
        _scroll.AddSubview(stack);

        NSLayoutConstraint.ActivateConstraints([
            _scroll.TopAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.TopAnchor),
            _scroll.BottomAnchor.ConstraintEqualTo(View.SafeAreaLayoutGuide.BottomAnchor),
            _scroll.LeadingAnchor.ConstraintEqualTo(View.LeadingAnchor),
            _scroll.TrailingAnchor.ConstraintEqualTo(View.TrailingAnchor),

            stack.TopAnchor.ConstraintEqualTo(_scroll.ContentLayoutGuide.TopAnchor, 20),
            stack.BottomAnchor.ConstraintEqualTo(_scroll.ContentLayoutGuide.BottomAnchor, -20),
            stack.LeadingAnchor.ConstraintEqualTo(_scroll.FrameLayoutGuide.LeadingAnchor, 24),
            stack.TrailingAnchor.ConstraintEqualTo(_scroll.FrameLayoutGuide.TrailingAnchor, -24),
        ]);

        _settingsChanged = (_, _) => InvokeOnMainThread(ApplyTheme);
        main.Settings.PropertyChanged += _settingsChanged;
        ApplyTheme();
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        ApplyTheme();
    }

    public override void TraitCollectionDidChange(UITraitCollection? previousTraitCollection)
    {
        base.TraitCollectionDidChange(previousTraitCollection);
        ApplyTheme();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_settingsChanged != null) main.Settings.PropertyChanged -= _settingsChanged;
            _settingsChanged = null;
        }
        base.Dispose(disposing);
    }

    private void ShowTransportPicker()
    {
        var alert = UIAlertController.Create("Default transport", "Choose preferred tunnel transport", UIAlertControllerStyle.Alert);
        for (var i = 0; i < main.Settings.TransportOptions.Count; i++)
        {
            var idx = i;
            var label = main.Settings.TransportOptions[i];
            alert.AddAction(UIAlertAction.Create(label, UIAlertActionStyle.Default, _ =>
            {
                main.Settings.DefaultTransportIndex = idx;
                ApplyTheme();
            }));
        }
        alert.AddAction(UIAlertAction.Create("Cancel", UIAlertActionStyle.Cancel, _ => { }));
        PresentViewController(alert, true, null);
    }

    private void ShowMtuPrompt()
    {
        var alert = UIAlertController.Create("TUN MTU", "Enter MTU between 576 and 1400", UIAlertControllerStyle.Alert);
        alert.AddTextField(tf =>
        {
            tf.KeyboardType = UIKeyboardType.NumberPad;
            tf.Text = main.Settings.MtuText;
        });
        alert.AddAction(UIAlertAction.Create("Cancel", UIAlertActionStyle.Cancel, _ => { }));
        alert.AddAction(UIAlertAction.Create("Save", UIAlertActionStyle.Default, _ =>
        {
            var text = alert.TextFields?[0].Text?.Trim() ?? "";
            if (int.TryParse(text, out var parsed) && parsed is >= 576 and <= 1400)
            {
                main.Settings.MtuText = parsed.ToString();
                ApplyTheme();
            }
            else
            {
                new iOSDialogService().Info("Invalid MTU", "MTU must be an integer between 576 and 1400.");
            }
        }));
        PresentViewController(alert, true, null);
    }

    private static void ConfigureButton(UIButton button, Action onClick)
    {
        button.Layer.CornerRadius = 18;
        button.ContentEdgeInsets = new UIEdgeInsets(14, 18, 14, 18);
        button.TouchUpInside += (_, _) => onClick();
    }

    private static void ConfigureSwitchRow(UIView row, UILabel label, UISwitch toggle, string title, Action<bool> onChanged)
    {
        row.Layer.CornerRadius = 18;
        label.Text = title;
        label.Font = UIFont.SystemFontOfSize(15, UIFontWeight.Medium);
        label.TranslatesAutoresizingMaskIntoConstraints = false;
        toggle.TranslatesAutoresizingMaskIntoConstraints = false;
        toggle.OnTintColor = UIColor.FromRGB(91, 141, 239);
        toggle.ValueChanged += (_, _) => onChanged(toggle.On);
        row.AddSubview(label);
        row.AddSubview(toggle);
        NSLayoutConstraint.ActivateConstraints([
            row.HeightAnchor.ConstraintGreaterThanOrEqualTo(52),
            label.LeadingAnchor.ConstraintEqualTo(row.LeadingAnchor, 18),
            label.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            toggle.TrailingAnchor.ConstraintEqualTo(row.TrailingAnchor, -16),
            toggle.CenterYAnchor.ConstraintEqualTo(row.CenterYAnchor),
            label.TrailingAnchor.ConstraintLessThanOrEqualTo(toggle.LeadingAnchor, -12),
        ]);
    }

    private void ApplyTheme()
    {
        var dark = AppDelegate.IsDarkTheme(main, TraitCollection);
        View!.BackgroundColor = dark ? UIColor.FromRGB(8, 12, 21) : UIColor.FromRGB(238, 243, 251);
        var cardBg = dark ? UIColor.FromRGBA(20, 30, 51, 200) : UIColor.White;
        var fg = dark ? UIColor.White : UIColor.FromRGB(14, 25, 45);

        var themeName = (AppTheme)main.Settings.ThemeIndex switch
        {
            AppTheme.Light => "Light",
            AppTheme.System => "System",
            _ => "Dark",
        };
        _themeBtn.BackgroundColor = cardBg;
        _themeBtn.SetTitleColor(fg, UIControlState.Normal);
        _themeBtn.SetTitle($"Theme: {themeName}", UIControlState.Normal);

        foreach (var (row, label) in new[]
        {
            (_killRow, _killLabel),
            (_autoReconnectRow, _autoReconnectLabel),
            (_stealthRow, _stealthLabel),
            (_ipv6Row, _ipv6Label),
        })
        {
            row.BackgroundColor = cardBg;
            label.TextColor = fg;
        }

        _killSwitch.On = main.Settings.KillSwitch;
        _autoReconnectSwitch.On = main.Settings.AutoReconnect;
        _stealthSwitch.On = main.Settings.StealthMode;
        _ipv6Switch.On = main.Settings.TunAllowIpv6;

        var transportIdx = Math.Clamp(main.Settings.DefaultTransportIndex, 0, main.Settings.TransportOptions.Count - 1);
        _transportBtn.BackgroundColor = cardBg;
        _transportBtn.SetTitleColor(fg, UIControlState.Normal);
        _transportBtn.SetTitle($"Default transport: {main.Settings.TransportOptions[transportIdx]}", UIControlState.Normal);

        _mtuBtn.BackgroundColor = cardBg;
        _mtuBtn.SetTitleColor(fg, UIControlState.Normal);
        _mtuBtn.SetTitle($"TUN MTU: {main.Settings.MtuText}", UIControlState.Normal);
    }
}

public sealed class RoutingViewController(MainViewModel main) : UITableViewController
{
    private NotifyCollectionChangedEventHandler? _rulesChanged;
    private PropertyChangedEventHandler? _settingsChanged;

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        TableView.SeparatorStyle = UITableViewCellSeparatorStyle.None;
        _rulesChanged = (_, _) => InvokeOnMainThread(TableView.ReloadData);
        _settingsChanged = (_, _) => InvokeOnMainThread(ApplyTheme);
        main.Routing.Rules.CollectionChanged += _rulesChanged;
        main.Settings.PropertyChanged += _settingsChanged;
        ApplyTheme();
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        ApplyTheme();
    }

    public override void TraitCollectionDidChange(UITraitCollection? previousTraitCollection)
    {
        base.TraitCollectionDidChange(previousTraitCollection);
        ApplyTheme();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_rulesChanged != null) main.Routing.Rules.CollectionChanged -= _rulesChanged;
            if (_settingsChanged != null) main.Settings.PropertyChanged -= _settingsChanged;
            _rulesChanged = null;
            _settingsChanged = null;
        }
        base.Dispose(disposing);
    }

    private void ApplyTheme()
    {
        var dark = AppDelegate.IsDarkTheme(main, TraitCollection);
        TableView.BackgroundColor = dark ? UIColor.FromRGB(8, 12, 21) : UIColor.FromRGB(238, 243, 251);
        TableView.ReloadData();
    }

    public override nint RowsInSection(UITableView tableView, nint section) => main.Routing.Rules.Count;

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
    {
        var cell = tableView.DequeueReusableCell("rule") ?? new UITableViewCell(UITableViewCellStyle.Subtitle, "rule");
        var rule = main.Routing.Rules[indexPath.Row];
        var dark = AppDelegate.IsDarkTheme(main, TraitCollection);
        cell.BackgroundColor = UIColor.Clear;
        cell.TextLabel!.Text = rule.Name;
        cell.TextLabel.TextColor = rule.Enabled
            ? (dark ? UIColor.White : UIColor.FromRGB(14, 25, 45))
            : UIColor.FromRGB(118, 136, 166);
        cell.DetailTextLabel!.Text = $"{rule.ActionDisplay} · {rule.ProtocolDisplay}";
        cell.DetailTextLabel.TextColor = UIColor.FromRGB(118, 136, 166);
        return cell;
    }

    public override void RowSelected(UITableView tableView, NSIndexPath indexPath)
    {
        var rule = main.Routing.Rules[indexPath.Row];
        rule.Enabled = !rule.Enabled;
        tableView.ReloadRows([indexPath], UITableViewRowAnimation.None);
        tableView.DeselectRow(indexPath, true);
    }
}

public sealed class LogsViewController(MainViewModel main) : UITableViewController
{
    private NotifyCollectionChangedEventHandler? _entriesChanged;
    private PropertyChangedEventHandler? _settingsChanged;

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        TableView.SeparatorStyle = UITableViewCellSeparatorStyle.None;
        TableView.RowHeight = 42;
        _entriesChanged = (_, _) => InvokeOnMainThread(TableView.ReloadData);
        _settingsChanged = (_, _) => InvokeOnMainThread(ApplyTheme);
        main.Logs.Entries.CollectionChanged += _entriesChanged;
        main.Settings.PropertyChanged += _settingsChanged;
        ApplyTheme();
    }

    public override void ViewWillAppear(bool animated)
    {
        base.ViewWillAppear(animated);
        ApplyTheme();
    }

    public override void TraitCollectionDidChange(UITraitCollection? previousTraitCollection)
    {
        base.TraitCollectionDidChange(previousTraitCollection);
        ApplyTheme();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_entriesChanged != null) main.Logs.Entries.CollectionChanged -= _entriesChanged;
            if (_settingsChanged != null) main.Settings.PropertyChanged -= _settingsChanged;
            _entriesChanged = null;
            _settingsChanged = null;
        }
        base.Dispose(disposing);
    }

    private void ApplyTheme()
    {
        var dark = AppDelegate.IsDarkTheme(main, TraitCollection);
        TableView.BackgroundColor = dark ? UIColor.FromRGB(8, 12, 21) : UIColor.FromRGB(238, 243, 251);
        TableView.ReloadData();
    }

    public override nint RowsInSection(UITableView tableView, nint section) => Math.Min(main.Logs.Entries.Count, 200);

    public override UITableViewCell GetCell(UITableView tableView, NSIndexPath indexPath)
    {
        var cell = tableView.DequeueReusableCell("log") ?? new UITableViewCell(UITableViewCellStyle.Default, "log");
        var entries = main.Logs.Entries;
        var entry = entries[entries.Count - 1 - indexPath.Row];
        var dark = AppDelegate.IsDarkTheme(main, TraitCollection);
        cell.BackgroundColor = UIColor.Clear;
        cell.TextLabel!.Text = $"{entry.Timestamp:HH:mm:ss}  {entry.Message}";
        cell.TextLabel.Font = UIFont.FromName("Menlo", 12) ?? UIFont.SystemFontOfSize(12);
        cell.TextLabel.TextColor = dark ? UIColor.FromRGB(215, 224, 238) : UIColor.FromRGB(31, 42, 60);
        cell.TextLabel.Lines = 2;
        return cell;
    }
}

internal sealed class NetworkExtensionBridge : IIosTunnelBridge, IDisposable
{
    private const string ExtensionId = "org.saturn.ui.ios.tunnel";
    private const string UserStoppedKey = "saturn_user_stopped";

    private NSObject? _statusObserver;
    private NETunnelProviderSession? _activeSession;
    private VpnTrafficCounters _lastCounters;
    private int _countersFetchInFlight;
    private volatile bool _appInitiatedStop;

    public event Action<VpnSessionState, string?>? TunnelStateChanged;
    public event Action? ExternalStopRequested;

    private void AttachStatusObserver(NEVpnConnection connection)
    {
        if (_statusObserver != null)
        {
            NSNotificationCenter.DefaultCenter.RemoveObserver(_statusObserver);
            _statusObserver = null;
        }
        _statusObserver = NSNotificationCenter.DefaultCenter.AddObserver(
            NEVpnConnection.StatusDidChangeNotification,
            _ =>
            {
                if (connection.Status == NEVpnStatus.Disconnected && !_appInitiatedStop)
                {
                    if (ConsumeUserStoppedFlag())
                    {
                        _activeSession = null;
                        _lastCounters = new VpnTrafficCounters();
                        ExternalStopRequested?.Invoke();
                        return;
                    }
                }

                var mapped = connection.Status switch
                {
                    NEVpnStatus.Connected => VpnSessionState.Connected,
                    NEVpnStatus.Connecting => VpnSessionState.Connecting,
                    NEVpnStatus.Reasserting => VpnSessionState.Recovering,
                    NEVpnStatus.Disconnecting => VpnSessionState.Stopping,
                    NEVpnStatus.Invalid => VpnSessionState.Failed,
                    _ => VpnSessionState.Stopped,
                };
                if (mapped == VpnSessionState.Stopped || mapped == VpnSessionState.Failed)
                {
                    _lastCounters = new VpnTrafficCounters();
                }
                TunnelStateChanged?.Invoke(mapped, mapped == VpnSessionState.Failed ? "The VPN configuration is invalid." : null);
            },
            connection);
    }

    private static NSArray ToNsArray(IEnumerable<string> values) =>
        NSArray.FromNSObjects(values.Select(v => (NSObject)new NSString(v)).ToArray());

    private static void ClearUserStoppedFlag()
    {
        using var defaults = new NSUserDefaults(iOSAppPaths.AppGroupIdentifier, NSUserDefaultsType.SuiteName);
        defaults?.SetBool(false, UserStoppedKey);
    }

    private static bool ConsumeUserStoppedFlag()
    {
        using var defaults = new NSUserDefaults(iOSAppPaths.AppGroupIdentifier, NSUserDefaultsType.SuiteName);
        if (defaults == null) return false;
        var stopped = defaults.BoolForKey(UserStoppedKey);
        if (stopped) defaults.SetBool(false, UserStoppedKey);
        return stopped;
    }

    public async Task StartTunnelAsync(iOSPacketTunnelConfig config, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(config.ConfigJson))
            throw new InvalidOperationException("Missing Saturn packet tunnel configuration.");

        _appInitiatedStop = false;
        _lastCounters = new VpnTrafficCounters();
        ClearUserStoppedFlag();

        var managers = await NETunnelProviderManager.LoadAllFromPreferencesAsync();
        var manager = managers.OfType<NETunnelProviderManager>().FirstOrDefault(m =>
            (m.ProtocolConfiguration as NETunnelProviderProtocol)?.ProviderBundleIdentifier == ExtensionId)
            ?? new NETunnelProviderManager();

        var providerConfiguration = new NSDictionary<NSString, NSObject>(
            new NSString[]
            {
                new NSString("config_json"),
                new NSString("mtu"),
                new NSString("appGroup"),
                new NSString("bundleIdentifier"),
                new NSString("allow_ipv6"),
                new NSString("dns"),
                new NSString("included_routes"),
                new NSString("excluded_routes"),
                new NSString("server_ips"),
            },
            new NSObject[]
            {
                new NSString(config.ConfigJson),
                NSNumber.FromInt32(config.Mtu),
                new NSString(iOSAppPaths.AppGroupIdentifier),
                new NSString(ExtensionId),
                NSNumber.FromBoolean(config.AllowIpv6),
                ToNsArray(config.DnsUpstreams),
                ToNsArray(config.IncludedRoutes),
                ToNsArray(config.ExcludedRoutes),
                ToNsArray(config.ServerIps),
            });

        var protocol = new NETunnelProviderProtocol
        {
            ProviderBundleIdentifier = ExtensionId,
            ServerAddress = config.Sni,
            ProviderConfiguration = providerConfiguration,
        };
        manager.ProtocolConfiguration = protocol;
        manager.LocalizedDescription = "Saturn";
        manager.Enabled = true;
        if (config.KillSwitch)
        {
            manager.OnDemandEnabled = true;
            manager.OnDemandRules = [new NEOnDemandRuleConnect()];
        }
        else
        {
            manager.OnDemandEnabled = false;
            manager.OnDemandRules = [];
        }
        await manager.SaveToPreferencesAsync();
        await manager.LoadFromPreferencesAsync();
        _activeSession = manager.Connection as NETunnelProviderSession;
        AttachStatusObserver(manager.Connection);

        var started = manager.Connection.StartVpnTunnel(out var error);
        if (!started)
            throw new InvalidOperationException(error?.LocalizedDescription ?? "Could not start the VPN tunnel.");

        var sawConnecting = manager.Connection.Status == NEVpnStatus.Connecting;
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = manager.Connection.Status;
            if (status == NEVpnStatus.Connecting || status == NEVpnStatus.Reasserting)
                sawConnecting = true;
            if (status == NEVpnStatus.Connected)
            {
                TunnelStateChanged?.Invoke(VpnSessionState.Connected, null);
                return;
            }
            if (status == NEVpnStatus.Invalid)
                throw new InvalidOperationException("The VPN configuration is invalid.");
            if (sawConnecting && status == NEVpnStatus.Disconnected)
                throw new InvalidOperationException("The VPN tunnel disconnected before establishing.");
            await Task.Delay(150, cancellationToken);
        }
        manager.Connection.StopVpnTunnel();
        throw new TimeoutException("The VPN tunnel did not connect within 45 seconds.");
    }

    public async Task StopTunnelAsync(TimeSpan timeout)
    {
        _appInitiatedStop = true;
        try
        {
            var managers = await NETunnelProviderManager.LoadAllFromPreferencesAsync();
            var manager = managers.OfType<NETunnelProviderManager>().FirstOrDefault(m =>
                (m.ProtocolConfiguration as NETunnelProviderProtocol)?.ProviderBundleIdentifier == ExtensionId)
                ?? managers.OfType<NETunnelProviderManager>().FirstOrDefault();
            if (manager != null)
            {
                if (manager.OnDemandEnabled || (manager.OnDemandRules?.Length ?? 0) > 0)
                {
                    manager.OnDemandEnabled = false;
                    manager.OnDemandRules = [];
                    await manager.SaveToPreferencesAsync();
                    await manager.LoadFromPreferencesAsync();
                }

                manager.Connection.StopVpnTunnel();
                var deadline = DateTime.UtcNow + timeout;
                while (DateTime.UtcNow < deadline)
                {
                    var st = manager.Connection.Status;
                    if (st is NEVpnStatus.Disconnected or NEVpnStatus.Invalid) break;
                    await Task.Delay(100);
                }
            }
        }
        catch { /* best effort */ }
        _activeSession = null;
        _lastCounters = new VpnTrafficCounters();
        TunnelStateChanged?.Invoke(VpnSessionState.Stopped, null);
    }

    public VpnTrafficCounters ReadCounters()
    {
        var session = _activeSession;
        if (session == null || session.Status != NEVpnStatus.Connected)
            return new VpnTrafficCounters();
        if (NSThread.IsMain)
            return _lastCounters;
        if (Interlocked.CompareExchange(ref _countersFetchInFlight, 1, 0) != 0)
            return _lastCounters;

        try
        {
            var tcs = new TaskCompletionSource<VpnTrafficCounters>(TaskCreationOptions.RunContinuationsAsynchronously);
            var msg = NSData.FromString("stats", NSStringEncoding.UTF8);
            if (msg == null)
            {
                Interlocked.Exchange(ref _countersFetchInFlight, 0);
                return _lastCounters;
            }

            var sent = session.SendProviderMessage(msg, out _, (NSData? response) =>
            {
                try
                {
                    if (response != null)
                    {
                        var json = NSString.FromData(response, NSStringEncoding.UTF8)?.ToString();
                        var parsed = iOSTunnelStatsParser.Parse(json);
                        _lastCounters = parsed;
                        tcs.TrySetResult(parsed);
                        return;
                    }
                }
                catch
                {
                    // Ignore malformed response.
                }
                tcs.TrySetResult(_lastCounters);
            });

            if (!sent)
            {
                Interlocked.Exchange(ref _countersFetchInFlight, 0);
                return _lastCounters;
            }

            tcs.Task.Wait(250);
            return _lastCounters;
        }
        catch
        {
            return _lastCounters;
        }
        finally
        {
            Interlocked.Exchange(ref _countersFetchInFlight, 0);
        }
    }

    public void Dispose()
    {
        if (_statusObserver != null)
        {
            NSNotificationCenter.DefaultCenter.RemoveObserver(_statusObserver);
            _statusObserver = null;
        }
        _activeSession = null;
    }
}

internal sealed class iOSUiDispatcher : IUiDispatcher
{
    public bool IsOnUiThread => NSThread.IsMain;
    public void Post(Action action) => DispatchQueue.MainQueue.DispatchAsync(action);
    public Task InvokeAsync(Action action)
    {
        var tcs = new TaskCompletionSource();
        DispatchQueue.MainQueue.DispatchAsync(() => { action(); tcs.SetResult(); });
        return tcs.Task;
    }
}

internal sealed class iOSClipboardService : IClipboardService
{
    public Task<string?> GetTextAsync() => Task.FromResult(UIPasteboard.General.String);
    public Task SetTextAsync(string text) { UIPasteboard.General.String = text; return Task.CompletedTask; }
}

internal sealed class iOSDialogService : IDialogService
{
    private static UIViewController? FindTopPresenter()
    {
        var window = UIApplication.SharedApplication.ConnectedScenes
            .OfType<UIWindowScene>()
            .SelectMany(scene => scene.Windows)
            .FirstOrDefault(w => w.IsKeyWindow);
        var presenter = window?.RootViewController;
        while (presenter?.PresentedViewController != null)
            presenter = presenter.PresentedViewController;
        return presenter;
    }

    public bool Confirm(string title, string message, string primary = "OK", bool danger = false)
    {
        if (!NSThread.IsMain)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            DispatchQueue.MainQueue.DispatchAsync(() =>
            {
                PresentConfirmAlert(title, message, primary, danger, result => tcs.TrySetResult(result));
            });
            return tcs.Task.GetAwaiter().GetResult();
        }

        var done = false;
        var confirmed = false;
        PresentConfirmAlert(title, message, primary, danger, result =>
        {
            confirmed = result;
            done = true;
        });
        while (!done)
        {
            NSRunLoop.Current.RunUntil(NSDate.FromTimeIntervalSinceNow(0.02));
        }
        return confirmed;
    }

    private static void PresentConfirmAlert(string title, string message, string primary, bool danger, Action<bool> onComplete)
    {
        var presenter = FindTopPresenter();
        if (presenter == null)
        {
            AppLog.Warn("ui", $"No presenter available for iOS confirm dialog: {title}");
            onComplete(false);
            return;
        }
        var alert = UIAlertController.Create(title, message, UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create("Cancel", UIAlertActionStyle.Cancel, _ => onComplete(false)));
        alert.AddAction(UIAlertAction.Create(
            primary,
            danger ? UIAlertActionStyle.Destructive : UIAlertActionStyle.Default,
            _ => onComplete(true)));
        presenter.PresentViewController(alert, true, null);
    }

    public void Info(string title, string message)
    {
        DispatchQueue.MainQueue.DispatchAsync(() =>
        {
            var presenter = FindTopPresenter();
            if (presenter == null) return;
            var alert = UIAlertController.Create(title, message, UIAlertControllerStyle.Alert);
            alert.AddAction(UIAlertAction.Create("OK", UIAlertActionStyle.Default, _ => { }));
            presenter.PresentViewController(alert, true, null);
        });
    }

    public Profile? EditProfile(Profile? existing, string title = "") => existing?.Clone();
    public ImportResult? ImportConfig(string initialText = "", bool subscriptionMode = false) => null;
    public RoutingRule? EditRule(RoutingRule? existing) => existing?.Clone();
    public string? OpenFile(string title, IReadOnlyList<FilePickerFilter> filters) => null;
    public string? SaveFile(string title, IReadOnlyList<FilePickerFilter> filters, string suggestedFileName) => null;
}

internal sealed class iOSLifecycle : IAppLifecycle
{
    public string Version =>
        NSBundle.MainBundle.ObjectForInfoDictionary("CFBundleShortVersionString")?.ToString() ?? "2.0.1";
    public string PlatformName => "iOS";
    public void Shutdown() { }
}
