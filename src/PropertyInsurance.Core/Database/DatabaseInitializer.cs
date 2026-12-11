using Microsoft.Data.Sqlite;

namespace PropertyInsurance.Core.Database;

public sealed class DatabaseInitializer(SqliteConnectionFactory connections)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using (var journal = connection.CreateCommand())
        {
            journal.CommandText = "PRAGMA journal_mode = WAL;";
            await journal.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = Schema;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await using var version = connection.CreateCommand();
        version.CommandText = """
            INSERT OR IGNORE INTO app_meta (meta_key, meta_value)
            VALUES ('schema_version', '1');
            """;
        await version.ExecuteNonQueryAsync(cancellationToken);
    }

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS app_meta (
            meta_key TEXT PRIMARY KEY,
            meta_value TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS users (
            username TEXT PRIMARY KEY COLLATE NOCASE,
            display_name TEXT NOT NULL,
            role TEXT NOT NULL CHECK (role IN
                ('Administrator','ServiceRepresentative','Underwriter','Adjuster','BillingClerk','Auditor')),
            password_salt BLOB,
            password_hash BLOB,
            active INTEGER NOT NULL DEFAULT 0 CHECK (active IN (0,1)),
            failed_attempts INTEGER NOT NULL DEFAULT 0 CHECK (failed_attempts >= 0),
            locked_until TEXT,
            must_change_password INTEGER NOT NULL DEFAULT 1 CHECK (must_change_password IN (0,1)),
            created_at TEXT NOT NULL,
            CHECK ((password_salt IS NULL AND password_hash IS NULL) OR
                   (length(password_salt) >= 16 AND length(password_hash) >= 32))
        );
        CREATE TABLE IF NOT EXISTS customers (
            customer_id TEXT PRIMARY KEY,
            first_name TEXT NOT NULL CHECK (length(trim(first_name)) BETWEEN 1 AND 80),
            last_name TEXT NOT NULL CHECK (length(trim(last_name)) BETWEEN 1 AND 80),
            email TEXT NOT NULL COLLATE NOCASE UNIQUE,
            phone TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'Active' CHECK (status IN ('Active','Inactive','Prospect')),
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_customers_name ON customers(last_name, first_name);
        CREATE TABLE IF NOT EXISTS properties (
            property_id TEXT PRIMARY KEY,
            customer_id TEXT NOT NULL REFERENCES customers(customer_id),
            address_line1 TEXT NOT NULL,
            city TEXT NOT NULL,
            state TEXT NOT NULL CHECK (length(state) = 2),
            postal_code TEXT NOT NULL,
            construction_type TEXT NOT NULL,
            year_built INTEGER NOT NULL CHECK (year_built BETWEEN 1800 AND 2100),
            protection_class INTEGER NOT NULL CHECK (protection_class BETWEEN 1 AND 10),
            insured_value_cents INTEGER NOT NULL CHECK (insured_value_cents > 0),
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_properties_customer ON properties(customer_id);
        CREATE TABLE IF NOT EXISTS property_history (
            property_history_id INTEGER PRIMARY KEY,
            property_id TEXT NOT NULL REFERENCES properties(property_id),
            action TEXT NOT NULL,
            details TEXT NOT NULL,
            created_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_property_history_property ON property_history(property_id, created_at DESC);
        CREATE TABLE IF NOT EXISTS policies (
            policy_number TEXT PRIMARY KEY,
            customer_id TEXT NOT NULL REFERENCES customers(customer_id),
            property_id TEXT NOT NULL REFERENCES properties(property_id),
            status TEXT NOT NULL CHECK (status IN
                ('Quoted','Referred','Approved','Active','Cancelled','Expired','Renewed')),
            effective_date TEXT NOT NULL,
            expiration_date TEXT NOT NULL,
            coverage_limit_cents INTEGER NOT NULL CHECK (coverage_limit_cents > 0),
            annual_premium_cents INTEGER NOT NULL CHECK (annual_premium_cents >= 0),
            risk_score INTEGER NOT NULL CHECK (risk_score BETWEEN 0 AND 100),
            created_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL,
            CHECK (expiration_date > effective_date)
        );
        CREATE INDEX IF NOT EXISTS ix_policies_customer ON policies(customer_id, status);
        CREATE INDEX IF NOT EXISTS ix_policies_dates ON policies(status, expiration_date);
        CREATE TABLE IF NOT EXISTS policy_coverages (
            coverage_id INTEGER PRIMARY KEY,
            policy_number TEXT NOT NULL REFERENCES policies(policy_number) ON DELETE CASCADE,
            coverage_code TEXT NOT NULL,
            limit_cents INTEGER NOT NULL CHECK (limit_cents >= 0),
            deductible_cents INTEGER NOT NULL CHECK (deductible_cents >= 0),
            UNIQUE(policy_number, coverage_code)
        );
        CREATE TABLE IF NOT EXISTS rate_factors (
            factor_code TEXT PRIMARY KEY,
            description TEXT NOT NULL,
            multiplier REAL NOT NULL CHECK (multiplier > 0),
            active INTEGER NOT NULL CHECK (active IN (0,1))
        );
        CREATE TABLE IF NOT EXISTS underwriting_referrals (
            referral_id INTEGER PRIMARY KEY,
            policy_number TEXT NOT NULL UNIQUE REFERENCES policies(policy_number),
            reason TEXT NOT NULL,
            status TEXT NOT NULL CHECK (status IN ('Open','Approved','Declined')),
            decision_by TEXT REFERENCES users(username),
            decision_note TEXT,
            created_at TEXT NOT NULL,
            decided_at TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_referrals_status ON underwriting_referrals(status, created_at);
        CREATE TABLE IF NOT EXISTS moratoriums (
            moratorium_id INTEGER PRIMARY KEY,
            state TEXT NOT NULL,
            peril TEXT NOT NULL,
            starts_on TEXT NOT NULL,
            ends_on TEXT NOT NULL,
            active INTEGER NOT NULL CHECK (active IN (0,1)),
            reason TEXT NOT NULL,
            CHECK (ends_on >= starts_on)
        );
        CREATE TABLE IF NOT EXISTS claims (
            claim_number TEXT PRIMARY KEY,
            policy_number TEXT NOT NULL REFERENCES policies(policy_number),
            status TEXT NOT NULL CHECK (status IN
                ('Open','Investigating','Reserved','Approved','Settled','Closed','FraudReview')),
            loss_date TEXT NOT NULL,
            loss_description TEXT NOT NULL,
            assigned_adjuster TEXT REFERENCES users(username),
            reserve_cents INTEGER NOT NULL DEFAULT 0 CHECK (reserve_cents >= 0),
            paid_cents INTEGER NOT NULL DEFAULT 0 CHECK (paid_cents >= 0),
            fraud_score INTEGER NOT NULL DEFAULT 0 CHECK (fraud_score BETWEEN 0 AND 100),
            created_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_claims_status ON claims(status, loss_date);
        CREATE TABLE IF NOT EXISTS claim_activities (
            activity_id INTEGER PRIMARY KEY,
            claim_number TEXT NOT NULL REFERENCES claims(claim_number) ON DELETE CASCADE,
            activity_type TEXT NOT NULL,
            note TEXT NOT NULL,
            created_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_claim_activity_claim ON claim_activities(claim_number, created_at);
        CREATE TABLE IF NOT EXISTS claim_reserves (
            reserve_id INTEGER PRIMARY KEY,
            claim_number TEXT NOT NULL REFERENCES claims(claim_number),
            amount_cents INTEGER NOT NULL CHECK (amount_cents > 0),
            reason TEXT NOT NULL,
            approved_by TEXT REFERENCES users(username),
            created_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS claim_payments (
            payment_id INTEGER PRIMARY KEY,
            claim_number TEXT NOT NULL REFERENCES claims(claim_number),
            amount_cents INTEGER NOT NULL CHECK (amount_cents > 0),
            payee TEXT NOT NULL,
            reference TEXT NOT NULL UNIQUE,
            status TEXT NOT NULL CHECK (status IN ('Issued','Voided')),
            created_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS subrogation_cases (
            subrogation_id INTEGER PRIMARY KEY,
            claim_number TEXT NOT NULL UNIQUE REFERENCES claims(claim_number),
            liable_party TEXT NOT NULL,
            estimated_recovery_cents INTEGER NOT NULL CHECK (estimated_recovery_cents > 0),
            recovered_cents INTEGER NOT NULL DEFAULT 0 CHECK (recovered_cents >= 0),
            status TEXT NOT NULL CHECK (status IN ('Open','Recovered','Closed')),
            opened_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL,
            CHECK (recovered_cents <= estimated_recovery_cents)
        );
        CREATE TABLE IF NOT EXISTS claim_recoveries (
            recovery_id INTEGER PRIMARY KEY,
            subrogation_id INTEGER NOT NULL REFERENCES subrogation_cases(subrogation_id),
            amount_cents INTEGER NOT NULL CHECK (amount_cents > 0),
            reference TEXT NOT NULL UNIQUE,
            received_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS invoices (
            invoice_number TEXT PRIMARY KEY,
            policy_number TEXT NOT NULL REFERENCES policies(policy_number),
            due_date TEXT NOT NULL,
            amount_due_cents INTEGER NOT NULL CHECK (amount_due_cents > 0),
            amount_paid_cents INTEGER NOT NULL DEFAULT 0 CHECK (amount_paid_cents >= 0),
            status TEXT NOT NULL CHECK (status IN ('Open','Partial','Paid','Overdue','Voided')),
            created_at TEXT NOT NULL,
            CHECK (amount_paid_cents <= amount_due_cents)
        );
        CREATE INDEX IF NOT EXISTS ix_invoices_status ON invoices(status, due_date);
        CREATE TABLE IF NOT EXISTS billing_payments (
            billing_payment_id INTEGER PRIMARY KEY,
            invoice_number TEXT NOT NULL REFERENCES invoices(invoice_number),
            amount_cents INTEGER NOT NULL CHECK (amount_cents > 0),
            payment_method TEXT NOT NULL,
            reference TEXT NOT NULL UNIQUE,
            status TEXT NOT NULL CHECK (status IN ('Posted','Refunded')),
            posted_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS payment_plans (
            payment_plan_id INTEGER PRIMARY KEY,
            invoice_number TEXT NOT NULL UNIQUE REFERENCES invoices(invoice_number),
            installment_count INTEGER NOT NULL CHECK (installment_count BETWEEN 2 AND 12),
            status TEXT NOT NULL CHECK (status IN ('Active','Complete','Cancelled')),
            created_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS payment_plan_installments (
            installment_id INTEGER PRIMARY KEY,
            payment_plan_id INTEGER NOT NULL REFERENCES payment_plans(payment_plan_id) ON DELETE CASCADE,
            sequence_number INTEGER NOT NULL CHECK (sequence_number BETWEEN 1 AND 12),
            due_date TEXT NOT NULL,
            amount_cents INTEGER NOT NULL CHECK (amount_cents > 0),
            status TEXT NOT NULL CHECK (status IN ('Scheduled','Paid','Late','Cancelled')),
            paid_at TEXT,
            UNIQUE(payment_plan_id, sequence_number)
        );
        CREATE INDEX IF NOT EXISTS ix_payment_plan_due ON payment_plan_installments(status, due_date);
        CREATE TABLE IF NOT EXISTS refunds (
            refund_id INTEGER PRIMARY KEY,
            billing_payment_id INTEGER NOT NULL REFERENCES billing_payments(billing_payment_id),
            amount_cents INTEGER NOT NULL CHECK (amount_cents > 0),
            reason TEXT NOT NULL,
            approved_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS commissions (
            commission_id INTEGER PRIMARY KEY,
            policy_number TEXT NOT NULL UNIQUE REFERENCES policies(policy_number),
            producer TEXT NOT NULL REFERENCES users(username),
            commission_rate REAL NOT NULL CHECK (commission_rate BETWEEN 0 AND 1),
            amount_cents INTEGER NOT NULL CHECK (amount_cents >= 0),
            status TEXT NOT NULL CHECK (status IN ('Accrued','Paid','Voided')),
            created_at TEXT NOT NULL,
            paid_at TEXT
        );
        CREATE TABLE IF NOT EXISTS treaties (
            treaty_code TEXT PRIMARY KEY,
            reinsurer TEXT NOT NULL,
            treaty_type TEXT NOT NULL,
            retention_cents INTEGER NOT NULL CHECK (retention_cents >= 0),
            limit_cents INTEGER NOT NULL CHECK (limit_cents > 0),
            effective_date TEXT NOT NULL,
            expiration_date TEXT NOT NULL,
            active INTEGER NOT NULL CHECK (active IN (0,1))
        );
        CREATE TABLE IF NOT EXISTS cessions (
            cession_id INTEGER PRIMARY KEY,
            treaty_code TEXT NOT NULL REFERENCES treaties(treaty_code),
            policy_number TEXT NOT NULL REFERENCES policies(policy_number),
            ceded_premium_cents INTEGER NOT NULL CHECK (ceded_premium_cents >= 0),
            ceded_limit_cents INTEGER NOT NULL CHECK (ceded_limit_cents >= 0),
            created_at TEXT NOT NULL,
            UNIQUE(treaty_code, policy_number)
        );
        CREATE TABLE IF NOT EXISTS documents (
            document_id INTEGER PRIMARY KEY,
            entity_type TEXT NOT NULL,
            entity_id TEXT NOT NULL,
            display_name TEXT NOT NULL,
            relative_path TEXT NOT NULL UNIQUE,
            content_type TEXT NOT NULL,
            sha256 TEXT NOT NULL,
            uploaded_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_documents_entity ON documents(entity_type, entity_id);
        CREATE TABLE IF NOT EXISTS work_items (
            work_item_id INTEGER PRIMARY KEY,
            title TEXT NOT NULL,
            description TEXT NOT NULL,
            entity_type TEXT,
            entity_id TEXT,
            assigned_to TEXT REFERENCES users(username),
            status TEXT NOT NULL CHECK (status IN ('Open','InProgress','Completed','Cancelled')),
            priority TEXT NOT NULL CHECK (priority IN ('Low','Normal','High','Urgent')),
            due_date TEXT NOT NULL,
            created_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL,
            completed_at TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_work_items_queue ON work_items(status, due_date, priority);
        CREATE TABLE IF NOT EXISTS notifications (
            notification_id INTEGER PRIMARY KEY,
            username TEXT NOT NULL REFERENCES users(username),
            title TEXT NOT NULL,
            message TEXT NOT NULL,
            read_at TEXT,
            created_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS correspondence_templates (
            template_code TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            entity_type TEXT NOT NULL CHECK (entity_type IN ('Claim','Policy','Invoice')),
            subject_template TEXT NOT NULL,
            body_template TEXT NOT NULL,
            active INTEGER NOT NULL CHECK (active IN (0,1))
        );
        CREATE TABLE IF NOT EXISTS correspondence (
            correspondence_id INTEGER PRIMARY KEY,
            template_code TEXT NOT NULL REFERENCES correspondence_templates(template_code),
            entity_type TEXT NOT NULL,
            entity_id TEXT NOT NULL,
            recipient_name TEXT NOT NULL,
            recipient_email TEXT NOT NULL,
            subject TEXT NOT NULL,
            body TEXT NOT NULL,
            created_by TEXT NOT NULL REFERENCES users(username),
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_correspondence_entity ON correspondence(entity_type, entity_id, created_at DESC);
        CREATE TABLE IF NOT EXISTS audit_events (
            audit_id INTEGER PRIMARY KEY,
            username TEXT NOT NULL REFERENCES users(username),
            action TEXT NOT NULL,
            entity_type TEXT NOT NULL,
            entity_id TEXT NOT NULL,
            outcome TEXT NOT NULL CHECK (outcome IN ('Success','Denied','Failure')),
            details TEXT NOT NULL DEFAULT '',
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_audit_time ON audit_events(created_at DESC);
        CREATE TABLE IF NOT EXISTS app_config (
            config_key TEXT PRIMARY KEY,
            config_value TEXT NOT NULL,
            updated_by TEXT REFERENCES users(username),
            updated_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS batch_runs (
            batch_run_id INTEGER PRIMARY KEY,
            job_name TEXT NOT NULL,
            status TEXT NOT NULL CHECK (status IN ('Running','Succeeded','Failed')),
            started_at TEXT NOT NULL,
            completed_at TEXT,
            processed_count INTEGER NOT NULL DEFAULT 0,
            message TEXT NOT NULL DEFAULT ''
        );
        CREATE TABLE IF NOT EXISTS batch_run_items (
            batch_item_id INTEGER PRIMARY KEY,
            batch_run_id INTEGER NOT NULL REFERENCES batch_runs(batch_run_id),
            entity_type TEXT NOT NULL,
            entity_id TEXT NOT NULL,
            outcome TEXT NOT NULL,
            details TEXT NOT NULL DEFAULT '',
            created_at TEXT NOT NULL
        );
        """;
}
