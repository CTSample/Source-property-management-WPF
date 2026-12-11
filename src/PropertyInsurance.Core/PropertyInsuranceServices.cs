using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;
using PropertyInsurance.Core.Services;

namespace PropertyInsurance.Core;

public sealed class PropertyInsuranceServices
{
    public PropertyInsuranceServices(DatabaseOptions options)
    {
        Connections = new SqliteConnectionFactory(options);
        Initializer = new DatabaseInitializer(Connections);
        Seeder = new SyntheticDataSeeder(Connections);
        PasswordHasher = new PasswordHasher();
        Authentication = new AuthenticationService(Connections, PasswordHasher);
        Administration = new AdministrationService(Connections, PasswordHasher);
        Customers = new CustomerService(Connections);
        Policies = new PolicyService(Connections);
        Claims = new ClaimsService(Connections);
        Billing = new BillingService(Connections);
        Underwriting = new UnderwritingService(Connections);
        Reinsurance = new ReinsuranceService(Connections);
        Workflow = new WorkflowService(Connections);
        Reporting = new ReportingService(Connections);
        BatchJobs = new BatchJobService(Connections);
    }

    public SqliteConnectionFactory Connections { get; }
    public DatabaseInitializer Initializer { get; }
    public SyntheticDataSeeder Seeder { get; }
    public PasswordHasher PasswordHasher { get; }
    public AuthenticationService Authentication { get; }
    public AdministrationService Administration { get; }
    public CustomerService Customers { get; }
    public PolicyService Policies { get; }
    public ClaimsService Claims { get; }
    public BillingService Billing { get; }
    public UnderwritingService Underwriting { get; }
    public ReinsuranceService Reinsurance { get; }
    public WorkflowService Workflow { get; }
    public ReportingService Reporting { get; }
    public BatchJobService BatchJobs { get; }
}
