using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;
using PropertyInsurance.Core.Services;

namespace PropertyInsurance.Tests;

public sealed class WorkflowIntegrationTests
{
    [Fact]
    public async Task SeedIsRelatedAndPersistsAfterDatabaseIsReopened()
    {
        await using var harness = await TestHarness.CreateAsync();
        var counts = await harness.Services.Seeder.GetCountsAsync();

        Assert.Equal(100L, counts.Customers);
        Assert.Equal(150L, counts.Properties);
        Assert.Equal(150L, counts.Policies);
        Assert.Equal(80L, counts.Claims);
        Assert.True(counts.OperationalRecords >= 500);
        Assert.Equal(10L, counts.Users);

        var reopened = new PropertyInsuranceServices(new DatabaseOptions(harness.DatabasePath));
        await reopened.Initializer.InitializeAsync();
        await reopened.Seeder.SeedIfEmptyAsync();
        Assert.Equal(counts, await reopened.Seeder.GetCountsAsync());
    }

    [Fact]
    public async Task OnlineBackupAndRestorePreserveAConsistentDatabaseSnapshot()
    {
        await using var harness = await TestHarness.CreateAsync();
        var countsBeforeBackup = await harness.Services.Seeder.GetCountsAsync();
        var backupPath = Path.Combine(harness.DirectoryPath, "training-backup.db");
        var maintenance = new DatabaseMaintenanceService(new DatabaseOptions(harness.DatabasePath));
        await maintenance.CreateBackupAsync(backupPath);

        await harness.Services.Customers.CreateAsync(
            harness.Admin,
            new CustomerDraft("Restore", "Verification", "restore-verification@example.invalid", "555-0123"));
        Assert.Equal(101L, (await harness.Services.Seeder.GetCountsAsync()).Customers);
        await Assert.ThrowsAsync<IOException>(() => maintenance.CreateBackupAsync(backupPath));

        await maintenance.RestoreAsync(backupPath);

        Assert.Equal(countsBeforeBackup, await harness.Services.Seeder.GetCountsAsync());
    }

    [Fact]
    public async Task LoginUsesPersistentPasswordHashAndAppliesLockout()
    {
        await using var harness = await TestHarness.CreateAsync();
        var session = await harness.Services.Authentication.SignInAsync("demo.admin", harness.AdminPassword);
        Assert.Equal(UserRole.Administrator, session.Role);
        Assert.False(session.MustChangePassword);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await Assert.ThrowsAsync<AuthenticationException>(() =>
                harness.Services.Authentication.SignInAsync("demo.admin", "WrongPasswordAa1"));
        }

        var locked = await Assert.ThrowsAsync<AuthenticationException>(() =>
            harness.Services.Authentication.SignInAsync("demo.admin", harness.AdminPassword));
        Assert.Contains("locked", locked.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ForcedPasswordChangePersistsANewSaltedCredential()
    {
        await using var harness = await TestHarness.CreateAsync();
        var temporaryPassword = NewPassword();
        await harness.Services.Administration.ResetUserPasswordAsync(
            harness.Admin,
            "demo.service1",
            temporaryPassword);

        var firstSignIn = await harness.Services.Authentication.SignInAsync("demo.service1", temporaryPassword);
        Assert.True(firstSignIn.MustChangePassword);
        var replacement = NewPassword();
        var updated = await harness.Services.Authentication.ChangePasswordAsync(firstSignIn, temporaryPassword, replacement);
        Assert.False(updated.MustChangePassword);
        Assert.Equal("demo.service1", updated.UserName);
        await Assert.ThrowsAsync<AuthenticationException>(() =>
            harness.Services.Authentication.SignInAsync("demo.service1", temporaryPassword));
        var newSignIn = await harness.Services.Authentication.SignInAsync("demo.service1", replacement);
        Assert.Equal(UserRole.ServiceRepresentative, newSignIn.Role);
    }

    [Fact]
    public async Task CustomerValidationRejectsDuplicateEmailWithoutPartialWrite()
    {
        await using var harness = await TestHarness.CreateAsync();
        var original = await harness.Services.Customers.SearchAsync(harness.Admin, "CUS-0001");
        var draft = new CustomerDraft("Synthetic", "Person", original[0].Email, "555-0199");

        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Customers.CreateAsync(harness.Admin, draft));
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Customers.CreateAsync(
                harness.Admin,
                new CustomerDraft("", "Person", "not-an-email", "555-0000")));

        Assert.Equal(100, (await harness.Services.Customers.SearchAsync(harness.Admin)).Count);
        var details = await harness.Services.Customers.GetDetailsAsync(harness.Admin, "CUS-0001");
        Assert.True(details.PropertyCount > 0);
        Assert.True(details.PolicyCount > 0);
        Assert.True(details.ClaimCount > 0);
    }

    [Fact]
    public async Task PropertyMaintenancePreservesOwnershipAndTracksLinkedPolicyHistory()
    {
        await using var harness = await TestHarness.CreateAsync();
        var propertyId = await harness.Services.Customers.AddPropertyAsync(
            harness.Admin,
            new PropertyDraft("CUS-0001", "12 Training Way", "Madison", "wi", "53703", "Brick", 2000, 5, 250000m));

        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Customers.UpdatePropertyAsync(
                harness.Admin,
                propertyId,
                new PropertyDraft("CUS-0002", "12 Training Way", "Madison", "WI", "53703", "Brick", 2000, 5, 250000m)));
        await harness.Services.Customers.UpdatePropertyAsync(
            harness.Admin,
            propertyId,
            new PropertyDraft("CUS-0001", "14 Training Way", "Madison", "WI", "53703", "Brick", 2000, 4, 275000m));

        var policyNumber = await harness.Services.Policies.QuoteAsync(
            harness.Admin,
            new QuoteRequest(
                "CUS-0001",
                propertyId,
                DateOnly.FromDateTime(DateTime.UtcNow.Date),
                200000m));
        var details = await harness.Services.Customers.GetPropertyDetailsAsync(harness.Admin, propertyId);
        Assert.Equal("CUS-0001", details.Property.CustomerId);
        Assert.Equal(275000m, details.Property.InsuredValue);
        Assert.Contains(details.Policies, policy => policy.PolicyNumber == policyNumber);
        Assert.Equal(new[] { "Updated", "Created" }, details.History.Select(entry => entry.Action));
    }

    [Fact]
    public async Task CustomerHistoryCombinesRelatedPolicyClaimAndBillingEvents()
    {
        await using var harness = await TestHarness.CreateAsync();
        var policyNumber = await harness.CreateBoundPolicyAsync();
        var claimNumber = await harness.Services.Claims.ReportLossAsync(
            harness.Admin,
            new ClaimDraft(
                policyNumber,
                DateOnly.FromDateTime(DateTime.UtcNow.Date),
                "Synthetic customer history loss",
                1000m));
        await harness.Services.Claims.AddActivityAsync(
            harness.Admin,
            claimNumber,
            "Inspection",
            "Synthetic history inspection.");

        var history = await harness.Services.Customers.GetHistoryAsync(harness.Admin, "CUS-0001");
        Assert.Contains(history, entry => entry.EntityType == "Property");
        Assert.Contains(history, entry => entry.EntityType == "Policy" && entry.EntityId == policyNumber);
        Assert.Contains(history, entry => entry.EntityType == "Claim" && entry.EntityId == claimNumber);
        Assert.Contains(history, entry => entry.EntityType == "Invoice");
        Assert.Contains(history, entry => entry.EntityType == "Claim activity" && entry.EntityId == claimNumber);
    }

    [Fact]
    public async Task QuoteReferralBindAndEndorsementUseValidTransitions()
    {
        await using var harness = await TestHarness.CreateAsync();
        var request = new QuoteRequest(
            "CUS-0009",
            "PROP-0009",
            DateOnly.FromDateTime(DateTime.UtcNow.Date),
            100000m);
        var policyNumber = await harness.Services.Policies.QuoteAsync(harness.Admin, request);
        var policy = (await harness.Services.Policies.SearchAsync(harness.Admin, policyNumber)).Single();
        Assert.Equal("Referred", policy.Status);

        await Assert.ThrowsAsync<AuthorizationException>(() =>
            harness.Services.Policies.DecideReferralAsync(harness.ServiceRepresentative, policyNumber, true, "Not permitted"));
        await harness.Services.Policies.DecideReferralAsync(harness.Underwriter, policyNumber, true, "Synthetic risk accepted");
        Assert.Equal("Approved", (await harness.Services.Policies.SearchAsync(harness.Admin, policyNumber)).Single().Status);

        var invoice = await harness.Services.Policies.BindAsync(harness.Admin, policyNumber);
        var bound = (await harness.Services.Policies.SearchAsync(harness.Admin, policyNumber)).Single();
        Assert.Equal("Active", bound.Status);
        Assert.True((await harness.Services.Billing.SearchInvoicesAsync(harness.Admin, invoice)).Any());
        Assert.Contains(await harness.Services.Reinsurance.GetCessionsAsync(harness.Admin, policyNumber),
            item => item.Policy == policyNumber);
        Assert.Contains(await harness.Services.Billing.GetCommissionsAsync(harness.Admin),
            item => item.PolicyNumber == policyNumber && item.Status == "Accrued");

        await harness.Services.Policies.EndorseAsync(harness.Admin, policyNumber, 110000m, "Synthetic coverage adjustment");
        var endorsed = (await harness.Services.Policies.SearchAsync(harness.Admin, policyNumber)).Single();
        Assert.Equal(110000m, endorsed.CoverageLimit);
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Policies.BindAsync(harness.Admin, policyNumber));

        await harness.Services.Policies.SetStatusAsync(harness.Admin, policyNumber, "Cancel", "Customer request");
        Assert.Equal("Cancelled", (await harness.Services.Policies.SearchAsync(harness.Admin, policyNumber)).Single().Status);
        await harness.Services.Policies.SetStatusAsync(harness.Admin, policyNumber, "Reinstate", "Payment received");
        Assert.Equal("Active", (await harness.Services.Policies.SearchAsync(harness.Admin, policyNumber)).Single().Status);
    }

    [Fact]
    public async Task ClaimIntakeReservePaymentAndCloseAreTransactional()
    {
        await using var harness = await TestHarness.CreateAsync();
        var policyNumber = await harness.CreateBoundPolicyAsync();
        var claimNumber = await harness.Services.Claims.ReportLossAsync(
            harness.Admin,
            new ClaimDraft(
                policyNumber,
                DateOnly.FromDateTime(DateTime.UtcNow.Date),
                "Synthetic wind damage",
                1000m));

        await harness.Services.Claims.AddActivityAsync(harness.Admin, claimNumber, "Inspection", "Synthetic inspection complete.");
        await harness.Services.Claims.SetReserveAsync(harness.Admin, claimNumber, 1000m, "Approved training estimate.");
        var paymentReference = await harness.Services.Claims.IssuePaymentAsync(
            harness.Admin,
            claimNumber,
            1000m,
            "Synthetic Policyholder");
        Assert.StartsWith("CLMP-", paymentReference, StringComparison.Ordinal);
        Assert.Equal("Settled", (await harness.Services.Claims.SearchAsync(harness.Admin, claimNumber)).Single().Status);
        var caseId = await harness.Services.Claims.OpenSubrogationCaseAsync(
            harness.Admin,
            claimNumber,
            "Synthetic liable party",
            800m);
        await harness.Services.Claims.RecordRecoveryAsync(harness.Admin, caseId, 300m);
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Claims.RecordRecoveryAsync(harness.Admin, caseId, 501m));
        await harness.Services.Claims.RecordRecoveryAsync(harness.Admin, caseId, 500m);
        var recoveryCase = Assert.Single(await harness.Services.Claims.GetSubrogationCasesAsync(harness.Admin, claimNumber));
        Assert.Equal("Recovered", recoveryCase.Status);
        Assert.Equal(800m, recoveryCase.Recovered);
        await harness.Services.Claims.CloseAsync(harness.Admin, claimNumber);
        Assert.Equal("Closed", (await harness.Services.Claims.SearchAsync(harness.Admin, claimNumber)).Single().Status);
        Assert.True((await harness.Services.Claims.GetActivitiesAsync(harness.Admin, claimNumber)).Count >= 6);

        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Claims.IssuePaymentAsync(harness.Admin, claimNumber, 1m, "Synthetic Policyholder"));
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Claims.ReportLossAsync(
                harness.Admin,
                new ClaimDraft(policyNumber, DateOnly.FromDateTime(DateTime.UtcNow.Date), "Invalid reserve", 0m)));
    }

    [Fact]
    public async Task FraudReviewIsAuditedAndPreventsClaimPayments()
    {
        await using var harness = await TestHarness.CreateAsync();
        var policyNumber = await harness.CreateBoundPolicyAsync();
        var claimNumber = await harness.Services.Claims.ReportLossAsync(
            harness.Admin,
            new ClaimDraft(
                policyNumber,
                DateOnly.FromDateTime(DateTime.UtcNow.Date),
                "Synthetic suspicious loss",
                1000m));

        await harness.Services.Claims.FlagForFraudReviewAsync(
            harness.Admin,
            claimNumber,
            "Synthetic referral for investigation.");

        Assert.Equal("FraudReview", (await harness.Services.Claims.SearchAsync(harness.Admin, claimNumber)).Single().Status);
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Claims.IssuePaymentAsync(harness.Admin, claimNumber, 10m, "Synthetic Policyholder"));
        Assert.Contains(
            await harness.Services.Claims.GetActivitiesAsync(harness.Admin, claimNumber),
            activity => activity.Type == "FraudReview");
    }

    [Fact]
    public async Task BillingSupportsPlansPaymentsRefundsAndApprovalRules()
    {
        await using var harness = await TestHarness.CreateAsync();
        var invoiceNumber = await harness.CreateInvoiceAsync();
        var invoice = (await harness.Services.Billing.SearchInvoicesAsync(harness.Admin, invoiceNumber)).Single();
        var planId = await harness.Services.Billing.CreatePaymentPlanAsync(
            harness.Admin,
            invoiceNumber,
            4,
            DateOnly.FromDateTime(DateTime.UtcNow.Date).AddDays(1));
        Assert.True(planId > 0);
        var installments = await harness.Services.Billing.GetInstallmentsAsync(harness.Admin, invoiceNumber);
        Assert.Equal(4, installments.Count);
        Assert.Equal(invoice.AmountDue - invoice.AmountPaid, installments.Sum(item => item.Amount));

        var installment = installments[0];
        var reference = string.Empty;
        foreach (var item in installments)
        {
            reference = await harness.Services.Billing.RecordInstallmentPaymentAsync(
                harness.Admin,
                item.InstallmentId,
                item.Amount,
                "ACH");
        }

        Assert.StartsWith("BILL-", reference, StringComparison.Ordinal);
        Assert.All(await harness.Services.Billing.GetInstallmentsAsync(harness.Admin, invoiceNumber),
            item => Assert.Equal("Paid", item.Status));
        Assert.Equal("Paid", (await harness.Services.Billing.SearchInvoicesAsync(harness.Admin, invoiceNumber)).Single().Status);

        await Assert.ThrowsAsync<AuthorizationException>(() =>
            harness.Services.Billing.RefundAsync(harness.ServiceRepresentative, reference, 1m, "Not authorized"));
        await harness.Services.Billing.RefundAsync(harness.Admin, reference, installment.Amount, "Duplicate synthetic payment");
        var afterRefund = (await harness.Services.Billing.SearchInvoicesAsync(harness.Admin, invoiceNumber)).Single();
        Assert.Equal(installment.Amount, afterRefund.AmountDue - afterRefund.AmountPaid);

        var paidCommission = (await harness.Services.Billing.GetCommissionsAsync(harness.Admin))
            .First(item => item.Status == "Accrued");
        await harness.Services.Billing.MarkCommissionPaidAsync(harness.Admin, paidCommission.CommissionId);
        Assert.Equal("Paid", (await harness.Services.Billing.GetCommissionsAsync(harness.Admin))
            .Single(item => item.CommissionId == paidCommission.CommissionId).Status);
    }

    [Fact]
    public async Task PaymentAndAuditRollbackTogetherWhenAuditInsertFails()
    {
        await using var harness = await TestHarness.CreateAsync();
        var invoiceNumber = await harness.CreateInvoiceAsync();
        await using (var connection = await harness.Services.Connections.OpenAsync())
        await using (var trigger = connection.CreateCommand())
        {
            trigger.CommandText = """
                CREATE TRIGGER reject_payment_audit
                BEFORE INSERT ON audit_events
                WHEN NEW.action = 'RecordBillingPayment'
                BEGIN
                    SELECT RAISE(ABORT, 'injected test failure');
                END;
                """;
            await trigger.ExecuteNonQueryAsync();
        }

        var invoiceBefore = (await harness.Services.Billing.SearchInvoicesAsync(harness.Admin, invoiceNumber)).Single();
        await Assert.ThrowsAsync<SqliteException>(() =>
            harness.Services.Billing.RecordPaymentAsync(harness.Admin, invoiceNumber, 10m, "ACH"));
        var invoiceAfter = (await harness.Services.Billing.SearchInvoicesAsync(harness.Admin, invoiceNumber)).Single();
        Assert.Equal(invoiceBefore.AmountPaid, invoiceAfter.AmountPaid);
        await using var verify = await harness.Services.Connections.OpenAsync();
        await using var command = verify.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM billing_payments WHERE invoice_number = $invoice;";
        command.Parameters.AddWithValue("$invoice", invoiceNumber);
        Assert.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task ConcurrentInvoicePaymentsCannotOverdrawBalance()
    {
        await using var harness = await TestHarness.CreateAsync();
        var invoiceNumber = await harness.CreateInvoiceAsync();
        var invoice = (await harness.Services.Billing.SearchInvoicesAsync(harness.Admin, invoiceNumber)).Single();
        var paymentAmount = decimal.Round(invoice.AmountDue * 0.75m, 2, MidpointRounding.AwayFromZero);

        var results = await Task.WhenAll(
            TryPaymentAsync(harness, invoiceNumber, paymentAmount),
            TryPaymentAsync(harness, invoiceNumber, paymentAmount));

        Assert.Equal(1, results.Count(result => result));
        var updated = (await harness.Services.Billing.SearchInvoicesAsync(harness.Admin, invoiceNumber)).Single();
        Assert.True(updated.AmountPaid <= updated.AmountDue);
    }

    [Fact]
    public async Task CsvExportEscapesSpreadsheetFormulasAndQuotes()
    {
        await using var harness = await TestHarness.CreateAsync();
        await using (var connection = await harness.Services.Connections.OpenAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE customers SET first_name = $name WHERE customer_id = 'CUS-0001';";
            command.Parameters.AddWithValue("$name", "=HYPERLINK(\"https://example.invalid\",\"click\")");
            await command.ExecuteNonQueryAsync();
        }

        var output = Path.Combine(harness.DirectoryPath, "report.csv");
        await harness.Services.Reporting.ExportCsvAsync(
            harness.Admin,
            "PolicyProduction",
            DateOnly.FromDateTime(DateTime.UtcNow.Date).AddDays(-2),
            DateOnly.FromDateTime(DateTime.UtcNow.Date).AddDays(2),
            output);
        var csv = await File.ReadAllTextAsync(output);
        Assert.Contains("\"'=HYPERLINK(\"\"https://example.invalid\"\",\"\"click\"\")", csv, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BatchJobsArePersistedAndRepeatWithoutDuplicateTasks()
    {
        await using var harness = await TestHarness.CreateAsync();
        var first = await harness.Services.BatchJobs.RunAsync(harness.Admin, "reserve-diary");
        var afterFirst = await CountReserveTasksAsync(harness);
        var second = await harness.Services.BatchJobs.RunAsync(harness.Admin, "reserve-diary");
        var afterSecond = await CountReserveTasksAsync(harness);

        Assert.Equal("Succeeded", first.Status);
        Assert.Equal("Succeeded", second.Status);
        Assert.True(first.ProcessedCount > 0);
        Assert.Equal(afterFirst, afterSecond);
        Assert.True((await harness.Services.BatchJobs.GetRecentRunsAsync(harness.Admin)).Count >= 2);
    }

    [Fact]
    public async Task AssignedTasksCreateUserScopedNotificationsThatCanBeReadOnce()
    {
        await using var harness = await TestHarness.CreateAsync();
        await harness.Services.Administration.SetUserActiveAsync(
            harness.Admin,
            harness.ServiceRepresentative.UserName,
            true);
        await harness.Services.Workflow.CreateWorkItemAsync(
            harness.Admin,
            "Synthetic follow-up",
            "Review a training record.",
            "Customer",
            "CUS-0001",
            harness.ServiceRepresentative.UserName,
            DateOnly.FromDateTime(DateTime.UtcNow.Date),
            "Normal");

        var notification = Assert.Single(await harness.Services.Workflow.GetNotificationsAsync(harness.ServiceRepresentative));
        Assert.Equal("Task assigned", notification.Title);
        Assert.Null(notification.ReadAt);
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Workflow.MarkNotificationReadAsync(harness.Admin, notification.NotificationId));
        await harness.Services.Workflow.MarkNotificationReadAsync(
            harness.ServiceRepresentative,
            notification.NotificationId);
        Assert.NotNull(Assert.Single(await harness.Services.Workflow.GetNotificationsAsync(
            harness.ServiceRepresentative)).ReadAt);
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Workflow.MarkNotificationReadAsync(
                harness.ServiceRepresentative,
                notification.NotificationId));
    }

    [Fact]
    public async Task CorrespondenceTemplatesRenderPersistedClaimPolicyAndInvoicePreviews()
    {
        await using var harness = await TestHarness.CreateAsync();
        var policyNumber = await harness.CreateBoundPolicyAsync();
        var claimNumber = await harness.Services.Claims.ReportLossAsync(
            harness.Admin,
            new ClaimDraft(
                policyNumber,
                DateOnly.FromDateTime(DateTime.UtcNow.Date),
                "Synthetic correspondence test loss",
                1000m));
        var invoiceNumber = (await harness.Services.Billing.SearchInvoicesAsync(harness.Admin, policyNumber))
            .Single().InvoiceNumber;
        var customer = (await harness.Services.Customers.SearchAsync(harness.Admin, "CUS-0001")).Single();

        var claimLetter = await harness.Services.Workflow.GenerateCorrespondenceAsync(
            harness.Admin,
            "CLAIM_ACK",
            claimNumber);
        var policyLetter = await harness.Services.Workflow.GenerateCorrespondenceAsync(
            harness.Admin,
            "POLICY_RENEWAL",
            policyNumber);
        var invoiceLetter = await harness.Services.Workflow.GenerateCorrespondenceAsync(
            harness.Admin,
            "BILLING_REMINDER",
            invoiceNumber);

        var claimPreview = await harness.Services.Workflow.GetCorrespondenceBodyAsync(harness.Admin, claimLetter);
        Assert.Contains(claimNumber, claimPreview, StringComparison.Ordinal);
        Assert.Contains($"{customer.FirstName} {customer.LastName}", claimPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", claimPreview, StringComparison.Ordinal);
        Assert.Contains(policyNumber, await harness.Services.Workflow.GetCorrespondenceBodyAsync(harness.Admin, policyLetter), StringComparison.Ordinal);
        Assert.Contains(invoiceNumber, await harness.Services.Workflow.GetCorrespondenceBodyAsync(harness.Admin, invoiceLetter), StringComparison.Ordinal);
        Assert.Equal(3, (await harness.Services.Workflow.SearchCorrespondenceAsync(harness.Admin)).Count);

        var auditor = new UserSession(
            "demo.auditor1",
            "Audit User",
            UserRole.Auditor,
            DateTimeOffset.UtcNow.AddHours(1));
        await Assert.ThrowsAsync<AuthorizationException>(() =>
            harness.Services.Workflow.GenerateCorrespondenceAsync(auditor, "CLAIM_ACK", claimNumber));
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Workflow.GenerateCorrespondenceAsync(harness.Admin, "CLAIM_ACK", policyNumber));
    }

    [Fact]
    public async Task DocumentUploadPersistsMetadataAndKeepsGeneratedPathInsideDocumentRoot()
    {
        await using var harness = await TestHarness.CreateAsync();
        var source = Path.Combine(harness.DirectoryPath, "synthetic.txt");
        await File.WriteAllTextAsync(source, "Synthetic training document.");
        var documentId = await harness.Services.Workflow.UploadDocumentAsync(
            harness.Admin,
            "Claim",
            "CLM-SAMPLE",
            source);
        var metadata = (await harness.Services.Workflow.GetDocumentsAsync(harness.Admin, "Claim", "CLM-SAMPLE")).Single();
        var storedPath = await harness.Services.Workflow.ResolveDocumentPathAsync(harness.Admin, metadata.DocumentId);

        Assert.False(string.IsNullOrWhiteSpace(documentId));
        Assert.True(File.Exists(storedPath));
        Assert.StartsWith(Path.GetFullPath(harness.Services.Connections.Options.DocumentDirectory), storedPath, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            harness.Services.Workflow.UploadDocumentAsync(harness.Admin, "Claim", "CLM-SAMPLE", source + ".exe"));
    }

    [Fact]
    public async Task ExpiredSessionsAndUnauthorizedRolesAreRejected()
    {
        await using var harness = await TestHarness.CreateAsync();
        var expired = harness.Admin with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) };
        await Assert.ThrowsAsync<AuthenticationException>(() =>
            harness.Services.Customers.SearchAsync(expired));
        await Assert.ThrowsAsync<AuthorizationException>(() =>
            harness.Services.Policies.DecideReferralAsync(
                harness.ServiceRepresentative,
                "POL-MISSING",
                true,
                "Service role cannot decide referrals."));
    }

    private static async Task<bool> TryPaymentAsync(TestHarness harness, string invoiceNumber, decimal amount)
    {
        try
        {
            await harness.Services.Billing.RecordPaymentAsync(harness.Admin, invoiceNumber, amount, "ACH");
            return true;
        }
        catch (DomainValidationException)
        {
            return false;
        }
    }

    private static async Task<long> CountReserveTasksAsync(TestHarness harness)
    {
        await using var connection = await harness.Services.Connections.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM work_items WHERE title = 'Reserve review' AND status = 'Open';";
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static string NewPassword() => $"{Guid.NewGuid():N}Aa1";

    private sealed class TestHarness : IAsyncDisposable
    {
        private TestHarness(string directoryPath, string adminPassword)
        {
            DirectoryPath = directoryPath;
            DatabasePath = Path.Combine(directoryPath, "training.db");
            AdminPassword = adminPassword;
            Services = new PropertyInsuranceServices(new DatabaseOptions(DatabasePath));
        }

        public string DirectoryPath { get; }
        public string DatabasePath { get; }
        public string AdminPassword { get; }
        public PropertyInsuranceServices Services { get; }
        public UserSession Admin { get; private set; } = null!;
        public UserSession ServiceRepresentative { get; } =
            new("demo.service1", "Service Representative", UserRole.ServiceRepresentative, DateTimeOffset.UtcNow.AddHours(1));
        public UserSession Underwriter { get; } =
            new("demo.underwriter1", "Underwriter", UserRole.Underwriter, DateTimeOffset.UtcNow.AddHours(1));

        public static async Task<TestHarness> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"pi-integration-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var harness = new TestHarness(directory, NewPassword());
            await harness.Services.Initializer.InitializeAsync();
            await harness.Services.Seeder.SeedIfEmptyAsync();
            await harness.Services.Authentication.BootstrapFirstAdministratorAsync(
                "demo.admin",
                "Integration Test Administrator",
                harness.AdminPassword);
            harness.Admin = await harness.Services.Authentication.SignInAsync("demo.admin", harness.AdminPassword);
            return harness;
        }

        public async Task<string> CreateBoundPolicyAsync()
        {
            var policy = await Services.Policies.QuoteAsync(
                Admin,
                new QuoteRequest(
                    "CUS-0001",
                    "PROP-0001",
                    DateOnly.FromDateTime(DateTime.UtcNow.Date),
                    100000m));
            var result = (await Services.Policies.SearchAsync(Admin, policy)).Single();
            if (result.Status == "Referred")
            {
                await Services.Policies.DecideReferralAsync(Underwriter, policy, true, "Synthetic test approval");
            }

            await Services.Policies.BindAsync(Admin, policy);
            return policy;
        }

        public async Task<string> CreateInvoiceAsync()
        {
            var policy = await CreateBoundPolicyAsync();
            return (await Services.Billing.SearchInvoicesAsync(Admin, policy)).Single().InvoiceNumber;
        }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(DirectoryPath))
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }

            return ValueTask.CompletedTask;
        }
    }
}
