namespace PropertyInsurance.Core;

public enum UserRole
{
    Administrator,
    ServiceRepresentative,
    Underwriter,
    Adjuster,
    BillingClerk,
    Auditor
}

public sealed record UserSession(
    string UserName,
    string DisplayName,
    UserRole Role,
    DateTimeOffset ExpiresAt,
    bool MustChangePassword = false)
{
    public bool IsExpired(DateTimeOffset now) => now >= ExpiresAt;
}

public sealed record Customer(
    string CustomerId,
    string FirstName,
    string LastName,
    string Email,
    string Phone,
    string Status,
    DateTimeOffset CreatedAt);

public sealed record CustomerDetails(
    Customer Customer,
    long PropertyCount,
    long PolicyCount,
    long ClaimCount);

public sealed record CustomerHistoryEntry(
    DateTimeOffset CreatedAt,
    string EntityType,
    string EntityId,
    string Summary);

public sealed record PropertyRisk(
    string PropertyId,
    string CustomerId,
    string AddressLine1,
    string City,
    string State,
    string PostalCode,
    string ConstructionType,
    int YearBuilt,
    int ProtectionClass,
    decimal InsuredValue);

public sealed record PropertyHistoryEntry(
    string Action,
    string Details,
    DateTimeOffset CreatedAt);

public sealed record PropertyDetails(
    PropertyRisk Property,
    IReadOnlyList<Policy> Policies,
    IReadOnlyList<PropertyHistoryEntry> History);

public sealed record Policy(
    string PolicyNumber,
    string CustomerId,
    string PropertyId,
    string Status,
    DateOnly EffectiveDate,
    DateOnly ExpirationDate,
    decimal CoverageLimit,
    decimal AnnualPremium,
    int RiskScore);

public sealed record Claim(
    string ClaimNumber,
    string PolicyNumber,
    string Status,
    DateOnly LossDate,
    string LossDescription,
    string AssignedAdjuster,
    decimal Reserve,
    decimal PaidAmount);

public sealed record SubrogationCase(
    long SubrogationId,
    string ClaimNumber,
    string LiableParty,
    decimal EstimatedRecovery,
    decimal Recovered,
    string Status);

public sealed record CustomerDraft(
    string FirstName,
    string LastName,
    string Email,
    string Phone);

public sealed record PropertyDraft(
    string CustomerId,
    string AddressLine1,
    string City,
    string State,
    string PostalCode,
    string ConstructionType,
    int YearBuilt,
    int ProtectionClass,
    decimal InsuredValue);

public sealed record QuoteRequest(
    string CustomerId,
    string PropertyId,
    DateOnly EffectiveDate,
    decimal CoverageLimit);

public sealed record ClaimDraft(
    string PolicyNumber,
    DateOnly LossDate,
    string LossDescription,
    decimal InitialReserve);

public sealed record Invoice(
    string InvoiceNumber,
    string PolicyNumber,
    DateOnly DueDate,
    decimal AmountDue,
    decimal AmountPaid,
    string Status);

public sealed record WorkItem(
    long WorkItemId,
    string Title,
    string Description,
    string AssignedTo,
    string Status,
    DateOnly DueDate,
    string Priority);

public sealed record ReportRow(string Label, string Category, decimal Amount, string Status);

public sealed record SeedCounts(
    long Customers,
    long Properties,
    long Policies,
    long Claims,
    long OperationalRecords,
    long Users);

public sealed record DashboardSummary(
    long ActivePolicies,
    long OpenClaims,
    long OpenReferrals,
    decimal PremiumReceivable,
    long OpenWorkItems,
    DateTimeOffset GeneratedAt);

public sealed record ReferralRow(
    long ReferralId,
    string PolicyNumber,
    string CustomerName,
    string Reason,
    string Status,
    DateTimeOffset CreatedAt);

public sealed record TreatySummary(
    string TreatyCode,
    string Reinsurer,
    string TreatyType,
    decimal Retention,
    decimal Limit,
    bool Active);

public sealed record AuditEvent(
    long AuditId,
    string UserName,
    string Action,
    string EntityType,
    string EntityId,
    string Outcome,
    string Details,
    DateTimeOffset CreatedAt);

public sealed record UserAccountSummary(
    string UserName,
    string DisplayName,
    UserRole Role,
    bool Active,
    bool HasPassword,
    int FailedAttempts,
    DateTimeOffset? LockedUntil);

public sealed record BatchRunSummary(
    long BatchRunId,
    string JobName,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    int ProcessedCount,
    string Message);

public sealed record MoratoriumEntry(
    long MoratoriumId,
    string State,
    string Peril,
    DateOnly StartsOn,
    DateOnly EndsOn,
    bool Active,
    string Reason);

public sealed record ConfigurationEntry(string Key, string Value, string UpdatedBy, DateTimeOffset UpdatedAt);

public sealed record CessionSummary(
    string Treaty,
    string Policy,
    decimal CededPremium,
    decimal CededLimit,
    DateTimeOffset CreatedAt);

public sealed record DocumentSummary(
    long DocumentId,
    string EntityType,
    string EntityId,
    string Name,
    string Sha256);

public sealed record NotificationSummary(
    long NotificationId,
    string Title,
    string Message,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt);

public sealed record CorrespondenceTemplate(
    string Code,
    string Name,
    string EntityType);

public sealed record CorrespondenceSummary(
    long CorrespondenceId,
    string TemplateName,
    string EntityType,
    string EntityId,
    string RecipientName,
    string RecipientEmail,
    string Subject,
    DateTimeOffset CreatedAt);

public sealed record PaymentPlanInstallment(
    long InstallmentId,
    string InvoiceNumber,
    int SequenceNumber,
    DateOnly DueDate,
    decimal Amount,
    string Status);

public sealed record CommissionSummary(
    long CommissionId,
    string PolicyNumber,
    string Producer,
    decimal Rate,
    decimal Amount,
    string Status,
    DateTimeOffset CreatedAt);

public sealed class DomainValidationException(string message) : Exception(message);

public sealed class AuthorizationException(string message) : Exception(message);

public sealed class AuthenticationException(string message) : Exception(message);
