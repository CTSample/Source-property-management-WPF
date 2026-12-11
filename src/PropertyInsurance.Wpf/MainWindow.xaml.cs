using System.Diagnostics;
using System.Globalization;
using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using PropertyInsurance.Core;
using PropertyInsurance.Core.Security;
using PropertyInsurance.Core.Services;

namespace PropertyInsurance.Wpf;

public partial class MainWindow : Window
{
    private readonly PropertyInsuranceServices _services;
    private UserSession? _session;
    private string _currentModule = "Dashboard";
    private bool _changingView;
    private bool _operationRunning;

    public MainWindow(PropertyInsuranceServices services)
    {
        InitializeComponent();
        _services = services;
        ReportCombo.ItemsSource = new[]
        {
            "PolicyProduction",
            "ClaimsLoss",
            "BillingReceivable",
            "Operational"
        };
        ReportCombo.SelectedIndex = 0;
        FromDatePicker.SelectedDate = DateTime.Today.AddYears(-1);
        ToDatePicker.SelectedDate = DateTime.Today;
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        LoginStatusText.Text = string.Empty;
        try
        {
            var userName = LoginUserBox.Text.Trim();
            var password = LoginPasswordBox.Password;
            var session = await Task.Run(() => _services.Authentication.SignInAsync(userName, password));
            LoginPasswordBox.Clear();
            if (session.MustChangePassword)
            {
                var changed = await ChangePasswordDialogAsync(session, force: true);
                if (!changed)
                {
                    await _services.Authentication.SignOutAsync(session);
                    LoginStatusText.Text = "Password change is required before continuing.";
                    return;
                }
            }

            _session = session;
            LoginPanel.Visibility = Visibility.Collapsed;
            ApplicationPanel.Visibility = Visibility.Visible;
            UserStatusText.Text = $"{session.DisplayName} ({session.Role})";
            BuildNavigation();
            await SelectModuleAsync("Dashboard");
        }
        catch (Exception exception)
        {
            LoginStatusText.Text = exception.Message;
        }
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not null)
        {
            try
            {
                await _services.Authentication.SignOutAsync(_session);
            }
            catch (Exception exception)
            {
                MessageBox.Show(exception.Message, "Sign out", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        _session = null;
        ApplicationPanel.Visibility = Visibility.Collapsed;
        LoginPanel.Visibility = Visibility.Visible;
        LoginPasswordBox.Clear();
        LoginStatusText.Text = "Signed out.";
        LoginUserBox.Focus();
    }

    private async void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not null)
        {
            await ChangePasswordDialogAsync(_session, force: false);
        }
    }

    private async Task<bool> ChangePasswordDialogAsync(UserSession session, bool force)
    {
        var fields = PromptDialog.Show(
            this,
            force ? "Set a new password" : "Change password",
            new PromptField("Current password", string.Empty, IsPassword: true),
            new PromptField("New password", string.Empty, IsPassword: true),
            new PromptField("Confirm new password", string.Empty, IsPassword: true));
        if (fields is null)
        {
            return false;
        }

        if (!string.Equals(fields[1], fields[2], StringComparison.Ordinal))
        {
            MessageBox.Show("The new passwords do not match.", "Password change", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        try
        {
            _session = await Task.Run(() =>
                _services.Authentication.ChangePasswordAsync(session, fields[0], fields[1]));
            FooterStatusText.Text = "Password changed. Your new password is stored as a salted PBKDF2 hash.";
            return true;
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "Password change", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void LoginPasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SignIn_Click(sender, e);
        }
    }

    private void BuildNavigation()
    {
        NavigationPanel.Children.Clear();
        var modules = new[]
        {
            ("Dashboard", "Workload overview"),
            ("Customers", "Customer search and maintenance"),
            ("Properties", "Property risks and linked locations"),
            ("Policies", "Quotes, bind, renew, endorse"),
            ("Claims", "Loss intake and claim handling"),
            ("Underwriting", "Referrals and moratoriums"),
            ("Billing", "Invoices, payments, refunds"),
            ("Reinsurance", "Treaties and cessions"),
            ("Workflow", "Tasks and claim documents"),
            ("Reports", "Filtered reports and CSV export"),
            ("Administration", "Users, audit, configuration"),
            ("Operations", "Repeatable local batch jobs")
        };
        foreach (var (name, description) in modules)
        {
            if (!CanOpenModule(name))
            {
                continue;
            }

            var button = new Button
            {
                Content = name,
                Tag = name,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                ToolTip = description,
                MinWidth = 0,
                Margin = new Thickness(2, 2, 2, 2)
            };
            button.Click += Navigation_Click;
            NavigationPanel.Children.Add(button);
        }
    }

    private bool CanOpenModule(string module)
    {
        if (_session is null)
        {
            return false;
        }

        return module switch
        {
            "Underwriting" or "Reinsurance" =>
                _session.Role is UserRole.Administrator or UserRole.Underwriter or UserRole.Auditor,
            "Billing" =>
                _session.Role is UserRole.Administrator or UserRole.ServiceRepresentative or UserRole.BillingClerk or UserRole.Auditor,
            "Administration" or "Operations" =>
                _session.Role is UserRole.Administrator or UserRole.Auditor,
            _ => true
        };
    }

    private async void Navigation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string module })
        {
            await SelectModuleAsync(module);
        }
    }

    private async Task SelectModuleAsync(string module)
    {
        _currentModule = module;
        _changingView = true;
        ModuleTitleText.Text = module;
        ModuleDescriptionText.Text = module switch
        {
            "Dashboard" => "Current workload and local system status",
            "Customers" => "Bounded customer search, duplicate checks, and property maintenance",
            "Properties" => "Risk details and customer-linked locations",
            "Policies" => "Rating, referrals, bind, endorsement, cancellation, and renewal",
            "Claims" => "First notice, assignment, reserves, payments, and settlement",
            "Underwriting" => "Referral decisions and synthetic peril moratoriums",
            "Billing" => "Durable invoices, posted payments, balances, and approved refunds",
            "Reinsurance" => "Local treaty inventory and policy cessions",
            "Workflow" => "Tasks, locally generated correspondence, notifications, and safe document storage",
            "Reports" => "Filtered policy, claims, billing, and operational data",
            "Administration" => "Role-controlled users, audit records, and configuration",
            "Operations" => "Idempotent local jobs and persisted run outcomes",
            _ => string.Empty
        };
        SearchBox.Clear();
        ModeCombo.ItemsSource = module switch
        {
            "Underwriting" => new[] { "Open referrals", "All referrals", "Moratoriums" },
            "Reinsurance" => new[] { "Treaties", "Cessions" },
            "Billing" => new[] { "Invoices", "Payment plans", "Commissions" },
            "Workflow" => new[] { "Tasks", "Claim documents", "Notifications", "Correspondence" },
            "Administration" => new[] { "Users", "Audit", "Configuration" },
            "Operations" => BatchJobService.JobNames,
            _ => null
        };
        ModeCombo.Visibility = ModeCombo.ItemsSource is null ? Visibility.Collapsed : Visibility.Visible;
        if (ModeCombo.ItemsSource is not null)
        {
            ModeCombo.SelectedIndex = 0;
        }

        ReportCombo.Visibility = module == "Reports" ? Visibility.Visible : Visibility.Collapsed;
        FromDatePicker.Visibility = module == "Reports" ||
            (module == "Administration" && ModeCombo.SelectedItem?.ToString() == "Audit")
            ? Visibility.Visible
            : Visibility.Collapsed;
        ToDatePicker.Visibility = FromDatePicker.Visibility;
        ExportButton.Visibility = module == "Reports" ? Visibility.Visible : Visibility.Collapsed;
        ConfigureButtons();
        _changingView = false;
        await RefreshCurrentViewAsync();
    }

    private void ConfigureButtons()
    {
        SetButton(NewButton, null);
        SetButton(ActionOneButton, null);
        SetButton(ActionTwoButton, null);
        SetButton(ActionThreeButton, null);
        SetButton(ActionFourButton, null);
        SetButton(ActionFiveButton, null);
        SetButton(ActionSixButton, null);
        SetButton(ActionSevenButton, null);
        switch (_currentModule)
        {
            case "Customers":
                SetButton(NewButton, "New customer");
                SetButton(ActionOneButton, "Add property");
                SetButton(ActionTwoButton, "Edit customer");
                SetButton(ActionThreeButton, "Customer details");
                break;
            case "Properties":
                SetButton(NewButton, "New property");
                SetButton(ActionOneButton, "Property details / history");
                SetButton(ActionTwoButton, "Edit property risk");
                break;
            case "Policies":
                SetButton(NewButton, "New quote");
                SetButton(ActionOneButton, "Bind");
                SetButton(ActionTwoButton, "Endorse");
                SetButton(ActionThreeButton, "Renew");
                SetButton(ActionFourButton, "Cancel / reinstate");
                break;
            case "Claims":
                if (_session?.Role is UserRole.Administrator or UserRole.ServiceRepresentative)
                {
                    SetButton(NewButton, "First notice");
                }

                if (_session?.Role is UserRole.Administrator or UserRole.Adjuster)
                {
                    SetButton(ActionOneButton, "Assign");
                    SetButton(ActionTwoButton, "Set reserve");
                    SetButton(ActionThreeButton, "Issue payment");
                    SetButton(ActionFourButton, "Close settled");
                    SetButton(ActionFiveButton, "Subrogation / recovery");
                    SetButton(ActionSixButton, "Claim activities");
                    SetButton(ActionSevenButton, "Fraud review");
                }

                break;
            case "Underwriting":
                if (ModeCombo.SelectedItem?.ToString() == "Moratoriums")
                {
                    if (_session?.Role is UserRole.Administrator or UserRole.Underwriter)
                    {
                        SetButton(ActionOneButton, "Deactivate");
                        SetButton(ActionThreeButton, "Add moratorium");
                    }
                }
                else if (_session?.Role is UserRole.Administrator or UserRole.Underwriter)
                {
                    SetButton(ActionOneButton, "Approve");
                    SetButton(ActionTwoButton, "Decline");
                }

                break;
            case "Billing":
                switch (ModeCombo.SelectedItem?.ToString())
                {
                    case "Payment plans":
                        SetButton(ActionOneButton, "Pay installment");
                        break;
                    case "Commissions":
                        if (_session?.Role == UserRole.Administrator)
                        {
                            SetButton(ActionOneButton, "Mark paid");
                        }

                        break;
                    default:
                        SetButton(ActionOneButton, "Record payment");
                        if (_session?.Role == UserRole.Administrator)
                        {
                            SetButton(ActionTwoButton, "Refund");
                        }

                        SetButton(ActionThreeButton, "Payment plan");
                        break;
                }

                break;
            case "Reinsurance":
                if (ModeCombo.SelectedItem?.ToString() == "Treaties")
                {
                    SetButton(NewButton, "Add treaty");
                }

                break;
            case "Workflow":
                if (ModeCombo.SelectedItem?.ToString() == "Correspondence")
                {
                    SetButton(NewButton, "Generate correspondence");
                    SetButton(ActionOneButton, "Preview letter");
                }
                else if (ModeCombo.SelectedItem?.ToString() == "Notifications")
                {
                    SetButton(ActionOneButton, "Mark read");
                }
                else if (ModeCombo.SelectedItem?.ToString() == "Claim documents")
                {
                    SetButton(NewButton, "Find claim docs");
                    SetButton(ActionOneButton, "Upload document");
                    SetButton(ActionTwoButton, "Open document");
                }
                else
                {
                    SetButton(NewButton, "New task");
                    SetButton(ActionOneButton, "Complete task");
                }

                break;
            case "Administration":
                switch (ModeCombo.SelectedItem?.ToString())
                {
                    case "Users":
                        if (_session?.Role == UserRole.Administrator)
                        {
                            SetButton(NewButton, "New user");
                        }

                        SetButton(ActionOneButton, "Reset password");
                        if (_session?.Role == UserRole.Administrator)
                        {
                            SetButton(ActionTwoButton, "Activate / disable");
                            SetButton(ActionThreeButton, "Change role");
                        }

                        break;
                    case "Configuration":
                        SetButton(ActionOneButton, "Update setting");
                        break;
                }

                break;
            case "Operations":
                if (_session?.Role == UserRole.Administrator)
                {
                    SetButton(NewButton, "Run selected job");
                }

                break;
        }
    }

    private static void SetButton(Button button, string? content)
    {
        button.Visibility = string.IsNullOrWhiteSpace(content) ? Visibility.Collapsed : Visibility.Visible;
        button.Content = content ?? string.Empty;
    }

    private async void ModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingView || _session is null)
        {
            return;
        }

        ConfigureButtons();
        if (_currentModule == "Administration" && ModeCombo.SelectedItem?.ToString() == "Audit")
        {
            FromDatePicker.Visibility = Visibility.Visible;
            ToDatePicker.Visibility = Visibility.Visible;
        }
        else if (_currentModule == "Administration")
        {
            FromDatePicker.Visibility = Visibility.Collapsed;
            ToDatePicker.Visibility = Visibility.Collapsed;
        }

        await RefreshCurrentViewAsync();
    }

    private async void ReportCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_changingView && _session is not null && _currentModule == "Reports")
        {
            await RefreshCurrentViewAsync();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(RefreshCurrentViewAsync, reload: false);
    }

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await RefreshCurrentViewAsync();
        }
    }

    private async Task RefreshCurrentViewAsync()
    {
        if (_session is null)
        {
            return;
        }

        try
        {
            IEnumerable rows = _currentModule switch
            {
                "Dashboard" => new[] { await _services.Reporting.GetDashboardAsync(_session) },
                "Customers" => await _services.Customers.SearchAsync(_session, SearchBox.Text),
                "Properties" => await _services.Customers.SearchPropertiesAsync(_session, SearchBox.Text),
                "Policies" => await _services.Policies.SearchAsync(_session, SearchBox.Text),
                "Claims" => await _services.Claims.SearchAsync(_session, SearchBox.Text),
                "Underwriting" => await RefreshUnderwritingAsync(),
                "Billing" => await RefreshBillingAsync(),
                "Reinsurance" => await RefreshReinsuranceAsync(),
                "Workflow" => await RefreshWorkflowAsync(),
                "Reports" => await _services.Reporting.GetReportAsync(
                    _session,
                    ReportCombo.SelectedItem?.ToString() ?? "PolicyProduction",
                    GetFromDate(),
                    GetToDate()),
                "Administration" => await RefreshAdministrationAsync(),
                "Operations" => await _services.BatchJobs.GetRecentRunsAsync(_session),
                _ => Array.Empty<object>()
            };
            ResultsGrid.ItemsSource = rows;
            var count = rows is System.Collections.ICollection collection ? collection.Count : 0;
            ResultStatusText.Text = $"{count} row(s) - refreshed {DateTime.Now:t}";
            FooterStatusText.Text = $"Database: {_services.Connections.Options.DatabasePath}";
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
    }

    private async Task<IEnumerable> RefreshUnderwritingAsync()
    {
        var mode = ModeCombo.SelectedItem?.ToString();
        return mode switch
        {
            "Moratoriums" => await _services.Underwriting.GetMoratoriumsAsync(_session!),
            "All referrals" => await _services.Underwriting.GetReferralQueueAsync(_session!, "All"),
            _ => await _services.Underwriting.GetReferralQueueAsync(_session!)
        };
    }

    private async Task<IEnumerable> RefreshReinsuranceAsync()
    {
        return ModeCombo.SelectedItem?.ToString() == "Cessions"
            ? await _services.Reinsurance.GetCessionsAsync(_session!, SearchBox.Text)
            : await _services.Underwriting.GetTreatiesAsync(_session!);
    }

    private async Task<IEnumerable> RefreshBillingAsync()
    {
        return ModeCombo.SelectedItem?.ToString() switch
        {
            "Payment plans" => await _services.Billing.GetInstallmentsAsync(_session!, SearchBox.Text),
            "Commissions" => await _services.Billing.GetCommissionsAsync(_session!),
            _ => await _services.Billing.SearchInvoicesAsync(_session!, SearchBox.Text)
        };
    }

    private async Task<IEnumerable> RefreshWorkflowAsync()
    {
        if (ModeCombo.SelectedItem?.ToString() == "Correspondence")
        {
            return await _services.Workflow.SearchCorrespondenceAsync(_session!, SearchBox.Text);
        }

        if (ModeCombo.SelectedItem?.ToString() == "Notifications")
        {
            return await _services.Workflow.GetNotificationsAsync(_session!);
        }

        if (ModeCombo.SelectedItem?.ToString() == "Claim documents")
        {
            var claimNumber = SearchBox.Text.Trim();
            if (claimNumber.Length == 0)
            {
                return Array.Empty<object>();
            }

            return await _services.Workflow.GetDocumentsAsync(_session!, "Claim", claimNumber);
        }

        return await _services.Workflow.GetWorkItemsAsync(_session!, includeCompleted: false);
    }

    private async Task<IEnumerable> RefreshAdministrationAsync()
    {
        return ModeCombo.SelectedItem?.ToString() switch
        {
            "Audit" => await _services.Administration.SearchAuditAsync(
                _session!,
                GetFromDate(),
                GetToDate(),
                SearchBox.Text),
            "Configuration" => await _services.Administration.GetConfigurationAsync(_session!),
            _ => await _services.Administration.GetUsersAsync(_session!)
        };
    }

    private async void New_Click(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync(async () =>
        {
            switch (_currentModule)
            {
                case "Customers":
                    await CreateCustomerAsync();
                    break;
                case "Properties":
                    await CreatePropertyAsync();
                    break;
                case "Policies":
                    await CreateQuoteAsync();
                    break;
                case "Claims":
                    await CreateClaimAsync();
                    break;
                case "Reinsurance":
                    await CreateTreatyAsync();
                    break;
                case "Workflow" when ModeCombo.SelectedItem?.ToString() == "Tasks":
                    await CreateTaskAsync();
                    break;
                case "Workflow" when ModeCombo.SelectedItem?.ToString() == "Correspondence":
                    await CreateCorrespondenceAsync();
                    break;
                case "Workflow" when ModeCombo.SelectedItem?.ToString() == "Claim documents":
                    SearchBox.Text = PromptDialog.Show(this, "Find claim documents",
                        new PromptField("Claim number"))?[0] ?? SearchBox.Text;
                    break;
                case "Administration" when ModeCombo.SelectedItem?.ToString() == "Users":
                    await CreateUserAsync();
                    break;
                case "Operations":
                    await RunSelectedJobAsync();
                    break;
            }
        });
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _session is null)
        {
            return;
        }

        await RunUiActionAsync(async () =>
        {
            var action = button.Tag?.ToString();
            switch (_currentModule)
            {
                case "Customers" when action == "One":
                    await CreatePropertyAsync();
                    break;
                case "Customers" when action == "Two":
                    await EditCustomerAsync();
                    break;
                case "Customers" when action == "Three":
                    await ShowCustomerDetailsAsync();
                    break;
                case "Properties":
                    await ApplyPropertyActionAsync(action);
                    break;
                case "Policies":
                    await ApplyPolicyActionAsync(action);
                    break;
                case "Claims":
                    await ApplyClaimActionAsync(action);
                    break;
                case "Underwriting":
                    await ApplyUnderwritingActionAsync(action);
                    break;
                case "Billing":
                    await ApplyBillingActionAsync(action);
                    break;
                case "Workflow":
                    await ApplyWorkflowActionAsync(action);
                    break;
                case "Administration":
                    await ApplyAdministrationActionAsync(action);
                    break;
            }
        });
    }

    private async Task CreateCustomerAsync()
    {
        var values = PromptDialog.Show(
            this,
            "Create customer",
            new PromptField("First name"),
            new PromptField("Last name"),
            new PromptField("Email"),
            new PromptField("Phone"));
        if (values is null)
        {
            return;
        }

        var id = await _services.Customers.CreateAsync(
            _session!,
            new CustomerDraft(values[0], values[1], values[2], values[3]));
        ResultStatusText.Text = $"Customer {id} created.";
    }

    private async Task EditCustomerAsync()
    {
        if (ResultsGrid.SelectedItem is not Customer customer)
        {
            throw new DomainValidationException("Select a customer row first.");
        }

        var values = PromptDialog.Show(
            this,
            $"Edit {customer.CustomerId}",
            new PromptField("First name", customer.FirstName),
            new PromptField("Last name", customer.LastName),
            new PromptField("Email", customer.Email),
            new PromptField("Phone", customer.Phone),
            new PromptField("Status (Active, Inactive, Prospect)", customer.Status));
        if (values is not null)
        {
            await _services.Customers.UpdateAsync(
                _session!,
                customer.CustomerId,
                new CustomerDraft(values[0], values[1], values[2], values[3]),
                values[4]);
        }
    }

    private async Task ShowCustomerDetailsAsync()
    {
        if (ResultsGrid.SelectedItem is not Customer customer)
        {
            throw new DomainValidationException("Select a customer row first.");
        }

        var details = await _services.Customers.GetDetailsAsync(_session!, customer.CustomerId);
        var history = await _services.Customers.GetHistoryAsync(_session!, customer.CustomerId);
        var timeline = history.Count == 0
            ? "No related history."
            : string.Join(Environment.NewLine, history.Select(item =>
                $"{item.CreatedAt:g}  {item.EntityType} {item.EntityId}: {item.Summary}"));
        MessageBox.Show(
            $"{details.Customer.FirstName} {details.Customer.LastName}\n" +
            $"Customer ID: {details.Customer.CustomerId}\nEmail: {details.Customer.Email}\n" +
            $"Properties: {details.PropertyCount}; Policies: {details.PolicyCount}; Claims: {details.ClaimCount}\n\n" +
            $"Recent linked history:\n{timeline}",
            "Customer details and history",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async Task CreatePropertyAsync()
    {
        var values = PromptDialog.Show(
            this,
            "Create property",
            new PromptField("Customer ID", SearchBox.Text),
            new PromptField("Street address"),
            new PromptField("City"),
            new PromptField("State (2 letters)"),
            new PromptField("Postal code"),
            new PromptField("Construction type", "Frame"),
            new PromptField("Year built", DateTime.Today.Year.ToString(CultureInfo.InvariantCulture)),
            new PromptField("Protection class (1-10)", "5"),
            new PromptField("Insured value (e.g. 250000.00)", "250000.00"));
        if (values is null)
        {
            return;
        }

        if (!int.TryParse(values[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) ||
            !int.TryParse(values[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var protection) ||
            !TryMoney(values[8], out var value))
        {
            throw new DomainValidationException("Year, protection class, or insured value is invalid.");
        }

        var id = await _services.Customers.AddPropertyAsync(
            _session!,
            new PropertyDraft(values[0], values[1], values[2], values[3], values[4], values[5], year, protection, value));
        ResultStatusText.Text = $"Property {id} created.";
    }

    private async Task ApplyPropertyActionAsync(string? action)
    {
        if (ResultsGrid.SelectedItem is not PropertyRisk property)
        {
            throw new DomainValidationException("Select a property row first.");
        }

        if (action == "One")
        {
            var details = await _services.Customers.GetPropertyDetailsAsync(_session!, property.PropertyId);
            var policies = details.Policies.Count == 0
                ? "No linked policies."
                : string.Join(Environment.NewLine, details.Policies.Select(item =>
                    $"{item.PolicyNumber} - {item.Status}, {item.EffectiveDate:yyyy-MM-dd} to {item.ExpirationDate:yyyy-MM-dd}"));
            var history = details.History.Count == 0
                ? "No maintenance history."
                : string.Join(Environment.NewLine, details.History.Select(item =>
                    $"{item.CreatedAt:g}  {item.Action}: {item.Details}"));
            MessageBox.Show(
                $"Property {property.PropertyId}\nOwner: {property.CustomerId}\nAddress: {property.AddressLine1}, {property.City}, {property.State} {property.PostalCode}\n" +
                $"Risk: {property.ConstructionType}, built {property.YearBuilt}, protection class {property.ProtectionClass}, insured value {property.InsuredValue:0.00}\n\n" +
                $"Linked policies:\n{policies}\n\nHistory:\n{history}",
                "Property details and history",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (action == "Two")
        {
            var values = PromptDialog.Show(
                this,
                $"Edit property {property.PropertyId}",
                new PromptField("Customer ID (ownership is fixed)", property.CustomerId),
                new PromptField("Street address", property.AddressLine1),
                new PromptField("City", property.City),
                new PromptField("State (2 letters)", property.State),
                new PromptField("Postal code", property.PostalCode),
                new PromptField("Construction type", property.ConstructionType),
                new PromptField("Year built", property.YearBuilt.ToString(CultureInfo.InvariantCulture)),
                new PromptField("Protection class (1-10)", property.ProtectionClass.ToString(CultureInfo.InvariantCulture)),
                new PromptField("Insured value", property.InsuredValue.ToString("0.00", CultureInfo.InvariantCulture)));
            if (values is null)
            {
                return;
            }

            if (!int.TryParse(values[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) ||
                !int.TryParse(values[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var protection) ||
                !TryMoney(values[8], out var value))
            {
                throw new DomainValidationException("Year, protection class, or insured value is invalid.");
            }

            await _services.Customers.UpdatePropertyAsync(
                _session!,
                property.PropertyId,
                new PropertyDraft(values[0], values[1], values[2], values[3], values[4], values[5], year, protection, value));
            ResultStatusText.Text = $"Property {property.PropertyId} updated; a history event was recorded.";
        }
    }

    private async Task CreateQuoteAsync()
    {
        var values = PromptDialog.Show(
            this,
            "Create policy quote",
            new PromptField("Customer ID"),
            new PromptField("Property ID"),
            new PromptField("Effective date (YYYY-MM-DD)", DateOnly.FromDateTime(DateTime.Today).AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            new PromptField("Coverage limit (e.g. 300000.00)", "300000.00"));
        if (values is null)
        {
            return;
        }

        if (!DateOnly.TryParseExact(values[2], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var effective) ||
            !TryMoney(values[3], out var limit))
        {
            throw new DomainValidationException("Effective date or coverage limit is invalid.");
        }

        var policy = await _services.Policies.QuoteAsync(
            _session!,
            new QuoteRequest(values[0], values[1], effective, limit));
        ResultStatusText.Text = $"Quote {policy} created.";
    }

    private async Task CreateClaimAsync()
    {
        var values = PromptDialog.Show(
            this,
            "First notice of loss",
            new PromptField("Policy number"),
            new PromptField("Loss date (YYYY-MM-DD)", DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            new PromptField("Loss description"),
            new PromptField("Initial reserve (e.g. 10000.00)", "10000.00"));
        if (values is null)
        {
            return;
        }

        if (!DateOnly.TryParseExact(values[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var lossDate) ||
            !TryMoney(values[3], out var reserve))
        {
            throw new DomainValidationException("Loss date or reserve amount is invalid.");
        }

        var claim = await _services.Claims.ReportLossAsync(
            _session!,
            new ClaimDraft(values[0], lossDate, values[2], reserve));
        ResultStatusText.Text = $"Claim {claim} created; first-notice, reserve, and audit records committed.";
    }

    private async Task CreateTreatyAsync()
    {
        var values = PromptDialog.Show(
            this,
            "Add reinsurance treaty",
            new PromptField("Treaty code"),
            new PromptField("Reinsurer"),
            new PromptField("Type (QuotaShare, ExcessOfLoss, Facultative)", "QuotaShare"),
            new PromptField("Retention", "0.00"),
            new PromptField("Limit", "1000000.00"),
            new PromptField("Effective date (YYYY-MM-DD)", DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            new PromptField("Expiration date (YYYY-MM-DD)", DateOnly.FromDateTime(DateTime.Today).AddYears(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        if (values is null)
        {
            return;
        }

        if (!TryMoney(values[3], out var retention) || !TryMoney(values[4], out var limit) ||
            !DateOnly.TryParseExact(values[5], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var effective) ||
            !DateOnly.TryParseExact(values[6], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiration))
        {
            throw new DomainValidationException("Treaty dates or amounts are invalid.");
        }

        await _services.Reinsurance.AddTreatyAsync(
            _session!,
            values[0],
            values[1],
            values[2],
            retention,
            limit,
            effective,
            expiration);
    }

    private async Task CreateTaskAsync()
    {
        var values = PromptDialog.Show(
            this,
            "Create workflow task",
            new PromptField("Title"),
            new PromptField("Description"),
            new PromptField("Entity type (optional)"),
            new PromptField("Entity ID (optional)"),
            new PromptField("Assigned username (optional)"),
            new PromptField("Due date (YYYY-MM-DD)", DateOnly.FromDateTime(DateTime.Today).AddDays(7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            new PromptField("Priority (Low, Normal, High, Urgent)", "Normal"));
        if (values is null)
        {
            return;
        }

        if (!DateOnly.TryParseExact(values[5], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var due))
        {
            throw new DomainValidationException("Task due date must use YYYY-MM-DD.");
        }

        await _services.Workflow.CreateWorkItemAsync(
            _session!,
            values[0],
            values[1],
            values[2],
            values[3],
            values[4],
            due,
            values[6]);
    }

    private async Task CreateCorrespondenceAsync()
    {
        var templates = await _services.Workflow.GetCorrespondenceTemplatesAsync(_session!);
        if (templates.Count == 0)
        {
            throw new InvalidOperationException("No active correspondence templates are configured.");
        }

        var choices = string.Join(
            "; ",
            templates.Select(template => $"{template.Code} ({template.EntityType}: {template.Name})"));
        var values = PromptDialog.Show(
            this,
            "Generate local correspondence preview",
            new PromptField($"Template code - {choices}", templates[0].Code),
            new PromptField("Entity ID"));
        if (values is null)
        {
            return;
        }

        var correspondenceId = await _services.Workflow.GenerateCorrespondenceAsync(
            _session!,
            values[0],
            values[1]);
        ResultStatusText.Text = $"Correspondence {correspondenceId} saved locally; nothing was sent.";
    }

    private async Task CreateUserAsync()
    {
        var values = PromptDialog.Show(
            this,
            "Create local application user",
            new PromptField("User name"),
            new PromptField("Display name"),
            new PromptField("Role", UserRole.ServiceRepresentative.ToString()),
            new PromptField("Temporary password", string.Empty, IsPassword: true),
            new PromptField("Confirm password", string.Empty, IsPassword: true));
        if (values is null)
        {
            return;
        }

        if (!Enum.TryParse<UserRole>(values[2], true, out var role) ||
            !string.Equals(values[3], values[4], StringComparison.Ordinal))
        {
            throw new DomainValidationException("Role is invalid or temporary passwords do not match.");
        }

        await _services.Administration.CreateUserAsync(_session!, values[0], values[1], role, values[3]);
        ResultStatusText.Text = "User created. The user must change the temporary password after signing in.";
    }

    private async Task ApplyPolicyActionAsync(string? action)
    {
        if (ResultsGrid.SelectedItem is not Policy policy)
        {
            throw new DomainValidationException("Select a policy row first.");
        }

        switch (action)
        {
            case "One":
                var invoice = await _services.Policies.BindAsync(_session!, policy.PolicyNumber);
                ResultStatusText.Text = $"Policy bound. Invoice {invoice} was created.";
                break;
            case "Two":
                var endorsement = PromptDialog.Show(
                    this,
                    $"Endorse {policy.PolicyNumber}",
                    new PromptField("New coverage limit", policy.CoverageLimit.ToString("0.00", CultureInfo.InvariantCulture)),
                    new PromptField("Reason"));
                if (endorsement is null)
                {
                    return;
                }

                if (!TryMoney(endorsement[0], out var coverage))
                {
                    throw new DomainValidationException("Coverage amount is invalid.");
                }

                await _services.Policies.EndorseAsync(_session!, policy.PolicyNumber, coverage, endorsement[1]);
                break;
            case "Three":
                var newPolicy = await _services.Policies.RenewAsync(_session!, policy.PolicyNumber);
                ResultStatusText.Text = $"Renewal quote {newPolicy} created.";
                break;
            case "Four":
                var decision = PromptDialog.Show(
                    this,
                    "Policy status",
                    new PromptField("Action (Cancel or Reinstate)", policy.Status == "Cancelled" ? "Reinstate" : "Cancel"),
                    new PromptField("Reason"));
                if (decision is null)
                {
                    return;
                }

                await _services.Policies.SetStatusAsync(_session!, policy.PolicyNumber, decision[0], decision[1]);
                break;
        }
    }

    private async Task ApplyClaimActionAsync(string? action)
    {
        if (ResultsGrid.SelectedItem is not Claim claim)
        {
            throw new DomainValidationException("Select a claim row first.");
        }

        switch (action)
        {
            case "One":
                var assign = PromptDialog.Show(this, "Assign adjuster", new PromptField("Active adjuster username"));
                if (assign is not null)
                {
                    await _services.Claims.AssignAsync(_session!, claim.ClaimNumber, assign[0]);
                }

                break;
            case "Two":
                var reserve = PromptDialog.Show(
                    this,
                    "Set claim reserve",
                    new PromptField("New total reserve", claim.Reserve.ToString("0.00", CultureInfo.InvariantCulture)),
                    new PromptField("Reason"));
                if (reserve is null)
                {
                    return;
                }

                if (!TryMoney(reserve[0], out var reserveAmount))
                {
                    throw new DomainValidationException("Reserve amount is invalid.");
                }

                await _services.Claims.SetReserveAsync(_session!, claim.ClaimNumber, reserveAmount, reserve[1]);
                break;
            case "Three":
                var payment = PromptDialog.Show(
                    this,
                    "Issue claim payment",
                    new PromptField("Amount"),
                    new PromptField("Payee"));
                if (payment is null)
                {
                    return;
                }

                if (!TryMoney(payment[0], out var amount))
                {
                    throw new DomainValidationException("Payment amount is invalid.");
                }

                var reference = await _services.Claims.IssuePaymentAsync(
                    _session!,
                    claim.ClaimNumber,
                    amount,
                    payment[1]);
                ResultStatusText.Text = $"Claim payment issued: {reference}.";
                break;
            case "Four":
                if (MessageBox.Show(
                        $"Close settled claim {claim.ClaimNumber}?",
                        "Confirm claim closure",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    await _services.Claims.CloseAsync(_session!, claim.ClaimNumber);
                }

                break;
            case "Five":
                var existingCase = (await _services.Claims.GetSubrogationCasesAsync(
                    _session!,
                    claim.ClaimNumber)).SingleOrDefault();
                if (existingCase is null)
                {
                    var details = PromptDialog.Show(
                        this,
                        $"Open recovery case for {claim.ClaimNumber}",
                        new PromptField("Liable party"),
                        new PromptField("Estimated recovery", claim.PaidAmount.ToString("0.00", CultureInfo.InvariantCulture)));
                    if (details is not null)
                    {
                        if (!TryMoney(details[1], out var estimate))
                        {
                            throw new DomainValidationException("Estimated recovery is invalid.");
                        }

                        await _services.Claims.OpenSubrogationCaseAsync(
                            _session!,
                            claim.ClaimNumber,
                            details[0],
                            estimate);
                    }
                }
                else if (existingCase.Status == "Open")
                {
                    var value = PromptDialog.Show(
                        this,
                        $"Record recovery for {claim.ClaimNumber}",
                        new PromptField(
                            $"Remaining estimate ({existingCase.EstimatedRecovery - existingCase.Recovered:0.00})"));
                    if (value is not null)
                    {
                        if (!TryMoney(value[0], out var recoveryAmount))
                        {
                            throw new DomainValidationException("Recovery amount is invalid.");
                        }

                        var recoveryReference = await _services.Claims.RecordRecoveryAsync(
                            _session!,
                            existingCase.SubrogationId,
                            recoveryAmount);
                        ResultStatusText.Text = $"Recovery recorded. Reference {recoveryReference}.";
                    }
                }
                else
                {
                    ResultStatusText.Text = $"Recovery case is {existingCase.Status}; no further amount is due.";
                }

                break;
            case "Six":
                var activities = await _services.Claims.GetActivitiesAsync(_session!, claim.ClaimNumber);
                var history = activities.Count == 0
                    ? "No recorded activities."
                    : string.Join(Environment.NewLine, activities.Select(item =>
                        $"{item.CreatedAt:g}  {item.Type}: {item.Note}"));
                MessageBox.Show(history, $"Activity history - {claim.ClaimNumber}", MessageBoxButton.OK, MessageBoxImage.Information);
                var activity = PromptDialog.Show(
                    this,
                    $"Add activity to {claim.ClaimNumber}",
                    new PromptField("Activity type"),
                    new PromptField("Note"));
                if (activity is not null)
                {
                    await _services.Claims.AddActivityAsync(_session!, claim.ClaimNumber, activity[0], activity[1]);
                }

                break;
            case "Seven":
                var reason = PromptDialog.Show(
                    this,
                    $"Refer {claim.ClaimNumber} for fraud review",
                    new PromptField("Review reason"));
                if (reason is not null)
                {
                    await _services.Claims.FlagForFraudReviewAsync(_session!, claim.ClaimNumber, reason[0]);
                }

                break;
        }
    }

    private async Task ApplyUnderwritingActionAsync(string? action)
    {
        if (ModeCombo.SelectedItem?.ToString() == "Moratoriums")
        {
            if (action == "Three")
            {
                await CreateMoratoriumAsync();
                return;
            }

            if (action == "One" && ResultsGrid.SelectedItem is MoratoriumEntry entry)
            {
                await _services.Underwriting.DeactivateMoratoriumAsync(_session!, entry.MoratoriumId);
                return;
            }
        }
        else if (ResultsGrid.SelectedItem is ReferralRow referral)
        {
            if (action == "One" || action == "Two")
            {
                var approved = action == "One";
                var note = PromptDialog.Show(
                    this,
                    approved ? "Approve referral" : "Decline referral",
                    new PromptField("Decision note"));
                if (note is not null)
                {
                    await _services.Policies.DecideReferralAsync(
                        _session!,
                        referral.PolicyNumber,
                        approved,
                        note[0]);
                }
            }
        }
        else
        {
            throw new DomainValidationException("Select a referral or moratorium row first.");
        }
    }

    private async Task CreateMoratoriumAsync()
    {
        var values = PromptDialog.Show(
            this,
            "Add underwriting moratorium",
            new PromptField("State"),
            new PromptField("Peril"),
            new PromptField("Start date (YYYY-MM-DD)"),
            new PromptField("End date (YYYY-MM-DD)"),
            new PromptField("Reason"));
        if (values is null)
        {
            return;
        }

        if (!DateOnly.TryParseExact(values[2], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !DateOnly.TryParseExact(values[3], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
        {
            throw new DomainValidationException("Moratorium dates must use YYYY-MM-DD.");
        }

        await _services.Underwriting.AddMoratoriumAsync(_session!, values[0], values[1], start, end, values[4]);
    }

    private async Task ApplyBillingActionAsync(string? action)
    {
        if (ModeCombo.SelectedItem?.ToString() == "Payment plans")
        {
            if (action == "One" && ResultsGrid.SelectedItem is PaymentPlanInstallment installment)
            {
                var method = PromptDialog.Show(
                    this,
                    $"Pay installment {installment.SequenceNumber}",
                    new PromptField("Method (ACH, Check, Cash, CardToken)", "ACH"));
                if (method is not null)
                {
                    var reference = await _services.Billing.RecordInstallmentPaymentAsync(
                        _session!,
                        installment.InstallmentId,
                        installment.Amount,
                        method[0]);
                    ResultStatusText.Text = $"Installment payment posted: {reference}.";
                }

                return;
            }

            throw new DomainValidationException("Select a scheduled payment-plan installment first.");
        }

        if (ModeCombo.SelectedItem?.ToString() == "Commissions")
        {
            if (action == "One" && ResultsGrid.SelectedItem is CommissionSummary commission)
            {
                await _services.Billing.MarkCommissionPaidAsync(_session!, commission.CommissionId);
                return;
            }

            throw new DomainValidationException("Select an accrued commission row first.");
        }

        if (action == "Three")
        {
            if (ResultsGrid.SelectedItem is not Invoice invoice)
            {
                throw new DomainValidationException("Select an invoice row first.");
            }

            var plan = PromptDialog.Show(
                this,
                $"Payment plan for {invoice.InvoiceNumber}",
                new PromptField("Installments (2-12)", "4"),
                new PromptField("First due date (YYYY-MM-DD)", DateOnly.FromDateTime(DateTime.Today).AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            if (plan is null)
            {
                return;
            }

            if (!int.TryParse(plan[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var installments) ||
                !DateOnly.TryParseExact(plan[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var due))
            {
                throw new DomainValidationException("Installment count or first due date is invalid.");
            }

            await _services.Billing.CreatePaymentPlanAsync(_session!, invoice.InvoiceNumber, installments, due);
            return;
        }

        if (action == "One")
        {
            if (ResultsGrid.SelectedItem is not Invoice invoice)
            {
                throw new DomainValidationException("Select an invoice row first.");
            }

            var payment = PromptDialog.Show(
                this,
                $"Payment for {invoice.InvoiceNumber}",
                new PromptField($"Outstanding balance ({invoice.AmountDue - invoice.AmountPaid:0.00})"),
                new PromptField("Method (ACH, Check, Cash, CardToken)", "ACH"));
            if (payment is null)
            {
                return;
            }

            if (!TryMoney(payment[0], out var amount))
            {
                throw new DomainValidationException("Payment amount is invalid.");
            }

            var reference = await _services.Billing.RecordPaymentAsync(
                _session!,
                invoice.InvoiceNumber,
                amount,
                payment[1]);
            ResultStatusText.Text = $"Payment posted. Reference {reference}.";
        }
        else if (action == "Two")
        {
            var refund = PromptDialog.Show(
                this,
                "Refund posted payment",
                new PromptField("Payment reference"),
                new PromptField("Refund amount"),
                new PromptField("Reason"));
            if (refund is null)
            {
                return;
            }

            if (!TryMoney(refund[1], out var amount))
            {
                throw new DomainValidationException("Refund amount is invalid.");
            }

            await _services.Billing.RefundAsync(_session!, refund[0], amount, refund[2]);
        }
    }

    private async Task ApplyWorkflowActionAsync(string? action)
    {
        if (ModeCombo.SelectedItem?.ToString() == "Correspondence")
        {
            if (action == "One" && ResultsGrid.SelectedItem is CorrespondenceSummary correspondence)
            {
                var body = await _services.Workflow.GetCorrespondenceBodyAsync(
                    _session!,
                    correspondence.CorrespondenceId);
                MessageBox.Show(
                    $"{correspondence.Subject}\n\nTo: {correspondence.RecipientName} <{correspondence.RecipientEmail}>\n\n{body}\n\nLocal preview only; not sent.",
                    "Correspondence preview",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            throw new DomainValidationException("Select a saved correspondence record first.");
        }

        if (ModeCombo.SelectedItem?.ToString() == "Notifications")
        {
            if (action == "One" && ResultsGrid.SelectedItem is NotificationSummary notification)
            {
                await _services.Workflow.MarkNotificationReadAsync(_session!, notification.NotificationId);
                return;
            }

            throw new DomainValidationException("Select an unread notification first.");
        }

        if (ModeCombo.SelectedItem?.ToString() == "Claim documents")
        {
            if (action == "One")
            {
                var entity = PromptDialog.Show(
                    this,
                    "Upload synthetic case document",
                    new PromptField("Entity type (Claim or Policy)", "Claim"),
                    new PromptField("Entity ID", SearchBox.Text));
                if (entity is null)
                {
                    return;
                }

                var dialog = new OpenFileDialog
                {
                    Title = "Choose a synthetic training document",
                    Filter = "Supported documents|*.txt;*.pdf;*.png;*.jpg;*.jpeg",
                    CheckFileExists = true,
                    Multiselect = false
                };
                if (dialog.ShowDialog(this) == true)
                {
                    var documentId = await _services.Workflow.UploadDocumentAsync(
                        _session!,
                        entity[0],
                        entity[1],
                        dialog.FileName);
                    SearchBox.Text = entity[1];
                    ResultStatusText.Text = $"Document {documentId} stored in the local document folder.";
                }
            }
            else if (action == "Two" && ResultsGrid.SelectedItem is DocumentSummary document)
            {
                var path = await _services.Workflow.ResolveDocumentPathAsync(_session!, document.DocumentId);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
        }
        else if (action == "One" && ResultsGrid.SelectedItem is WorkItem task)
        {
            await _services.Workflow.CompleteWorkItemAsync(_session!, task.WorkItemId);
        }
    }

    private async Task ApplyAdministrationActionAsync(string? action)
    {
        switch (ModeCombo.SelectedItem?.ToString())
        {
            case "Users" when ResultsGrid.SelectedItem is UserAccountSummary user:
                switch (action)
                {
                    case "One":
                        var reset = PromptDialog.Show(
                            this,
                            $"Reset password for {user.UserName}",
                            new PromptField("Temporary password", string.Empty, IsPassword: true),
                            new PromptField("Confirm password", string.Empty, IsPassword: true));
                        if (reset is null)
                        {
                            return;
                        }

                        if (!string.Equals(reset[0], reset[1], StringComparison.Ordinal))
                        {
                            throw new DomainValidationException("Entered passwords do not match.");
                        }

                        await _services.Administration.ResetUserPasswordAsync(_session!, user.UserName, reset[0]);
                        break;
                    case "Two":
                        await _services.Administration.SetUserActiveAsync(_session!, user.UserName, !user.Active);
                        break;
                    case "Three":
                        var role = PromptDialog.Show(
                            this,
                            $"Change role for {user.UserName}",
                            new PromptField("Role", user.Role.ToString()));
                        if (role is not null && Enum.TryParse<UserRole>(role[0], true, out var parsedRole))
                        {
                            await _services.Administration.SetUserRoleAsync(_session!, user.UserName, parsedRole);
                        }
                        else if (role is not null)
                        {
                            throw new DomainValidationException("Role name is invalid.");
                        }

                        break;
                }

                break;
            case "Configuration" when action == "One":
                var setting = PromptDialog.Show(
                    this,
                    "Update application setting",
                    new PromptField("Key (see current list)"),
                    new PromptField("Integer value"));
                if (setting is not null)
                {
                    await _services.Administration.UpdateConfigurationAsync(_session!, setting[0], setting[1]);
                }

                break;
            default:
                throw new DomainValidationException("Select a user row or choose Configuration.");
        }
    }

    private async Task RunSelectedJobAsync()
    {
        if (_session?.Role != UserRole.Administrator)
        {
            throw new AuthorizationException("Only an administrator can run batch jobs from the desktop.");
        }

        var name = ModeCombo.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new DomainValidationException("Select a batch job.");
        }

        var result = await _services.BatchJobs.RunAsync(_session, name);
        ResultStatusText.Text = $"{result.JobName}: {result.Status}; {result.ProcessedCount} item(s).";
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Export filtered report",
            Filter = "CSV file (*.csv)|*.csv",
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = $"{ReportCombo.SelectedItem}-{DateTime.Today:yyyyMMdd}.csv"
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await RunUiActionAsync(async () =>
        {
            await _services.Reporting.ExportCsvAsync(
                _session!,
                ReportCombo.SelectedItem?.ToString() ?? "PolicyProduction",
                GetFromDate(),
                GetToDate(),
                dialog.FileName);
            ResultStatusText.Text = $"Report exported to {dialog.FileName}.";
        }, reload: false);
    }

    private async Task RunUiActionAsync(Func<Task> action, bool reload = true)
    {
        if (_operationRunning)
        {
            return;
        }

        _operationRunning = true;
        ToolbarPanel.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            await action();
            if (reload)
            {
                await RefreshCurrentViewAsync();
            }
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            ToolbarPanel.IsEnabled = true;
            RefreshButton.IsEnabled = true;
            _operationRunning = false;
        }
    }

    private void ShowError(Exception exception)
    {
        ResultStatusText.Text = "Action failed. No success was recorded.";
        MessageBox.Show(
            exception.Message,
            "Property Insurance Training System",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        if (exception is AuthenticationException)
        {
            _session = null;
            ApplicationPanel.Visibility = Visibility.Collapsed;
            LoginPanel.Visibility = Visibility.Visible;
            LoginStatusText.Text = exception.Message;
        }
    }

    private DateOnly GetFromDate() =>
        DateOnly.FromDateTime(FromDatePicker.SelectedDate ?? DateTime.Today.AddYears(-1));

    private DateOnly GetToDate() =>
        DateOnly.FromDateTime(ToDatePicker.SelectedDate ?? DateTime.Today);

    private void ResultsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResultsGrid.SelectedItem is not null)
        {
            FooterStatusText.Text = $"Selected: {ResultsGrid.SelectedItem.GetType().Name}";
        }
    }

    private static bool TryMoney(string text, out decimal amount) =>
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out amount);
}
