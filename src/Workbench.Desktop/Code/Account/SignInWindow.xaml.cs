using System.Windows;

namespace Workbench.Desktop;

// Sign in, or create an account (name, optional company code, email, password). Raises SignedIn once there is a session.
public partial class SignInWindow : Window
{
    const int MinimumPassword = 6;
    readonly SupabaseClient _client;

    public event Action? SignedIn;

    public SignInWindow(SupabaseClient client, string? message = null)
    {
        InitializeComponent();
        _client = client;
        if (message is not null) ShowError(message);
        Loaded += (_, _) => EmailBox.Focus();
    }

    bool Creating => CreateMode.IsChecked == true;

    void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (SubmitText is null) return; // Fires once while InitializeComponent is still building the form; SubmitText is its last named element.
        NameSection.Visibility = Creating ? Visibility.Visible : Visibility.Collapsed;
        Heading.Text = Creating ? "Create your account" : "Welcome back";
        Subheading.Text = Creating ? "Join your company with its code, or leave it blank for an office of your own." : "Sign in to your workspace.";
        SubmitText.Text = Creating ? "Create account" : "Sign in";
        ForgotLink.Visibility = Creating ? Visibility.Collapsed : Visibility.Visible;
        ShowError(null);
        (Creating ? NameBox : EmailBox).Focus();
    }

    async void Submit(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var email = EmailBox.Text.Trim();
        var password = PasswordBox.Password;
        var code = CompanyBox.Text.Trim();
        var problem = Creating && name.Length == 0 ? "Enter your name."
            : !email.Contains('@') ? "Enter your email address."
            : password.Length == 0 ? "Enter your password."
            : Creating && password.Length < MinimumPassword ? $"Use a password of at least {MinimumPassword} characters."
            : null;
        if (problem is not null)
        {
            ShowError(problem);
            return;
        }

        SetBusy(true);
        try
        {
            if (Creating)
            {
                // Check the code first, so a typo doesn't make an account that belongs nowhere.
                if (code.Length > 0 && await _client.CompanyForCodeAsync(code) is null)
                {
                    ShowError($"No company uses the code {code}. Check it with your company's admin.");
                    return;
                }
                if (!await _client.SignUpAsync(name, email, password, code))
                {
                    // Email confirmation is on: no session until the link is clicked.
                    SignInMode.IsChecked = true;
                    PasswordBox.Clear();
                    ShowInfo($"Check {email} for a link to confirm your account, then sign in here.");
                    return;
                }
            }
            else await _client.SignInAsync(email, password);
            SignedIn?.Invoke();
        }
        catch (SupabaseException ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    CancellationTokenSource? _gitLab;

    // Opens GitLab's sign-in in the browser and waits for it; pressing the button again cancels the wait.
    async void GitLab_Click(object sender, RoutedEventArgs e)
    {
        if (_gitLab is not null) { _gitLab.Cancel(); return; }
        if (GitLabSettings.FromAssets().Mock)
        {
            ShowInfo("GitLab is in demo mode (Assets/Account/gitlab.json): sign in with your email, and Levy uses its mock GitLab.");
            return;
        }
        _gitLab = new CancellationTokenSource();
        SubmitButton.IsEnabled = false;
        GitLabText.Text = "Cancel GitLab sign-in";
        ShowInfo("Finish signing in to GitLab in your browser. Levy will continue on its own.");
        try
        {
            await _client.SignInWithGitLabAsync(GitLabSettings.FromAssets(), _gitLab.Token);
            SignedIn?.Invoke();
        }
        catch (OperationCanceledException) { ShowInfo("GitLab sign-in cancelled."); }
        catch (SupabaseException ex) { ShowError(ex.Message); }
        finally
        {
            _gitLab.Dispose();
            _gitLab = null;
            SubmitButton.IsEnabled = true;
            GitLabText.Text = "Sign in with GitLab";
        }
    }

    // Forgot password ---------------------------------------------------------------------------------------------------

    enum ResetStep { Email, Link, Password }

    ResetStep _step;
    PasswordReset? _reset;
    CancellationTokenSource? _waiting;
    string? _resetCode;

    void Forgot_Click(object sender, RoutedEventArgs e)
    {
        ResetEmailBox.Text = EmailBox.Text.Trim();
        ShowReset(true);
        GoTo(ResetStep.Email);
        ResetEmailBox.Focus();
    }

    void BackToSignIn_Click(object sender, RoutedEventArgs e)
    {
        StopReset();
        if (ResetEmailBox.Text.Trim().Length > 0) EmailBox.Text = ResetEmailBox.Text.Trim();
        ShowReset(false);
        PasswordBox.Focus();
    }

    void Resend_Click(object sender, RoutedEventArgs e)
    {
        StopReset();
        GoTo(ResetStep.Email);
        Reset_Click(sender, e);
    }

    async void Reset_Click(object sender, RoutedEventArgs e)
    {
        switch (_step)
        {
            case ResetStep.Email: await SendResetLinkAsync(); break;
            case ResetStep.Link: UsePastedLink(); break;
            case ResetStep.Password: await SetNewPasswordAsync(); break;
        }
    }

    async Task SendResetLinkAsync()
    {
        var email = ResetEmailBox.Text.Trim();
        if (!email.Contains('@')) { ShowResetError("Enter the email address you sign in with."); return; }
        SetResetBusy(true, "Sending…");
        try
        {
            _reset = await _client.StartPasswordResetAsync(email, GitLabSettings.FromAssets().CallbackPort);
            GoTo(ResetStep.Link);
            ShowResetInfo($"If {email} has a Levy account, a reset link is on its way. Open it on this PC and Levy carries on by itself.");
            _ = WaitForLinkAsync(_reset);
        }
        catch (SupabaseException ex) { ShowResetError(ex.Message); }
        finally { SetResetBusy(false); }
    }

    // Picks up the link when it's opened in this PC's browser.
    async Task WaitForLinkAsync(PasswordReset reset)
    {
        _waiting = new CancellationTokenSource();
        try
        {
            _resetCode = await SupabaseClient.WaitForResetCodeAsync(reset, _waiting.Token);
            GoTo(ResetStep.Password);
            ShowResetInfo("Link received. Choose your new password.");
            Activate();
            NewPasswordBox.Focus();
        }
        catch (OperationCanceledException) { }
        catch (SupabaseException ex) when (_step == ResetStep.Link) { ShowResetError(ex.Message); }
    }

    void UsePastedLink()
    {
        if (SupabaseClient.ResetCodeFrom(ResetLinkBox.Text) is not { } code)
        {
            ShowResetError("Paste the whole address from your browser after opening the reset link. It contains code=…");
            return;
        }
        _waiting?.Cancel();
        _resetCode = code;
        GoTo(ResetStep.Password);
        ShowResetError(null);
        NewPasswordBox.Focus();
    }

    async Task SetNewPasswordAsync()
    {
        var password = NewPasswordBox.Password;
        if (password.Length < MinimumPassword) { ShowResetError($"Use a password of at least {MinimumPassword} characters."); return; }
        if (password != ConfirmPasswordBox.Password) { ShowResetError("The two passwords don't match."); return; }
        if (_reset is null || _resetCode is null) { GoTo(ResetStep.Email); return; }
        SetResetBusy(true, "Saving…");
        try
        {
            await _client.FinishPasswordResetAsync(_reset, _resetCode, password);
            StopReset();
            SignedIn?.Invoke();
        }
        catch (SupabaseException ex)
        {
            // An expired or already-used link can't be retried; offer a new one.
            ShowResetError(ex.IsRejection ? $"{ex.Message} The link may have expired or been used already. Send a new one." : ex.Message);
            ResendLink.Visibility = Visibility.Visible;
        }
        finally { SetResetBusy(false); }
    }

    void GoTo(ResetStep step)
    {
        _step = step;
        ResetEmailStep.Visibility = step == ResetStep.Email ? Visibility.Visible : Visibility.Collapsed;
        ResetLinkStep.Visibility = step == ResetStep.Link ? Visibility.Visible : Visibility.Collapsed;
        ResetPasswordStep.Visibility = step == ResetStep.Password ? Visibility.Visible : Visibility.Collapsed;
        ResendLink.Visibility = step == ResetStep.Email ? Visibility.Collapsed : Visibility.Visible;
        ResetSubheading.Text = step switch
        {
            ResetStep.Email => "Enter the email you sign in with, and we'll email you a reset link.",
            ResetStep.Link => "Check your inbox and open the reset link.",
            _ => "Choose a new password. You'll be signed in when it's saved.",
        };
        ResetButtonText.Text = ResetLabel;
        if (step == ResetStep.Email) { ShowResetError(null); NewPasswordBox.Clear(); ConfirmPasswordBox.Clear(); ResetLinkBox.Clear(); }
    }

    string ResetLabel => _step switch { ResetStep.Email => "Email me a reset link", ResetStep.Link => "Continue", _ => "Save password and sign in" };

    void ShowReset(bool reset)
    {
        SignInPanel.Visibility = reset ? Visibility.Collapsed : Visibility.Visible;
        ResetPanel.Visibility = reset ? Visibility.Visible : Visibility.Collapsed;
        SubmitButton.IsDefault = !reset;
        ResetButton.IsDefault = reset;
        Title = reset ? "Levy · Reset password" : "Levy · Sign in";
    }

    void StopReset()
    {
        _waiting?.Cancel();
        _reset?.Dispose();
        _reset = null;
        _resetCode = null;
    }

    protected override void OnClosed(EventArgs e)
    {
        StopReset();
        base.OnClosed(e);
    }

    void SetResetBusy(bool busy, string? label = null)
    {
        ResetButton.IsEnabled = !busy;
        ResetButtonText.Text = busy && label is not null ? label : ResetLabel;
        Cursor = busy ? System.Windows.Input.Cursors.Wait : null;
    }

    void ShowResetError(string? message)
    {
        ResetError.Text = message ?? "";
        ResetError.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        ResetInfo.Visibility = Visibility.Collapsed;
    }

    void ShowResetInfo(string message)
    {
        ResetInfo.Text = message;
        ResetInfo.Visibility = Visibility.Visible;
        ResetError.Visibility = Visibility.Collapsed;
    }

    void SetBusy(bool busy)
    {
        GitLabButton.IsEnabled = !busy;
        SubmitButton.IsEnabled = !busy;
        SubmitText.Text = busy ? (Creating ? "Creating account…" : "Signing in…") : Creating ? "Create account" : "Sign in";
        Cursor = busy ? System.Windows.Input.Cursors.Wait : null;
    }

    void ShowError(string? message)
    {
        ErrorLine.Text = message ?? "";
        ErrorLine.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        InfoLine.Visibility = Visibility.Collapsed;
    }

    void ShowInfo(string message)
    {
        InfoLine.Text = message;
        InfoLine.Visibility = Visibility.Visible;
        ErrorLine.Visibility = Visibility.Collapsed;
    }
}
