-- AR payment import: per-domain profiles and defaults, deposit-number counters, payer-to-customer aliases, and an audit/duplicate-guard table.
-- Applied by ArPaymentsMigrationService (ArPayments:RunMigrationsOnStartup) through MigrationRunner with schema 'arpay'.
-- Additive only: a new schema, plus one disabled ToolDefinitions row and two disabled profiles whose account numbers are left blank.

-- One row per company/domain group. The signed-in user's email domain picks the profile; no matching profile means no access.
CREATE TABLE arpay.Profiles
(
    ProfileKey        NVARCHAR(40)   NOT NULL CONSTRAINT PK_arpay_Profiles PRIMARY KEY,
    DisplayName       NVARCHAR(100)  NOT NULL,
    -- Comma-separated email domains that use this profile, for example "stdair.com". A domain may appear in only one profile (enforced by the admin page).
    EmailDomains      NVARCHAR(400)  NOT NULL,
    -- P21 company ID written to column Q of the header and column D of the details file.
    CompanyId         NVARCHAR(8)    NOT NULL CONSTRAINT DF_arpay_Profiles_CompanyId DEFAULT (N'1'),
    -- The surface name of the dbo.McpClientCredentials row used to reach this company's P21 Toolbox tenant for customer lookup.
    McpSurface        NVARCHAR(80)   NULL,
    -- Deposit number template, for example {ind}-{initials}-{date:yyMMdd}-{seq}. See DepositNumberTemplate.
    DepositTemplate   NVARCHAR(100)  NOT NULL CONSTRAINT DF_arpay_Profiles_DepositTemplate DEFAULT (N'{ind}-{initials}-{date:yyMMdd}-{seq}'),
    DepositIndicator  NVARCHAR(20)   NOT NULL CONSTRAINT DF_arpay_Profiles_DepositIndicator DEFAULT (N'AIAR'),
    -- When 0 the generated deposit number is shown read-only on the confirm screen.
    DepositOverridable BIT           NOT NULL CONSTRAINT DF_arpay_Profiles_DepositOverridable DEFAULT (0),
    -- Disabled: nothing is written anywhere except downloads. TestFolder: also writes to TestFolderPath. P21Pickup: writes to PickupFolderPath.
    DeliveryMode      NVARCHAR(20)   NOT NULL CONSTRAINT DF_arpay_Profiles_DeliveryMode DEFAULT (N'Disabled'),
    TestFolderPath    NVARCHAR(500)  NULL,
    PickupFolderPath  NVARCHAR(500)  NULL,
    -- How far the invoice total may differ from the payment total before delivery is blocked. Normally 0.
    AmountTolerance   DECIMAL(9,2)   NOT NULL CONSTRAINT DF_arpay_Profiles_AmountTolerance DEFAULT (0),
    -- Optional: pin a specific dbo.AiProviders row. It must still be approved for financial processing.
    AiProviderId      INT            NULL,
    IsEnabled         BIT            NOT NULL CONSTRAINT DF_arpay_Profiles_IsEnabled DEFAULT (0),
    CreatedUtc        DATETIME2      NOT NULL CONSTRAINT DF_arpay_Profiles_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc        DATETIME2      NOT NULL CONSTRAINT DF_arpay_Profiles_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_arpay_Profiles_DeliveryMode CHECK (DeliveryMode IN (N'Disabled', N'TestFolder', N'P21Pickup'))
);

-- The values that fill the import files, and which of them the person at the confirm screen may change.
CREATE TABLE arpay.ProfileDefaults
(
    ProfileKey      NVARCHAR(40)  NOT NULL CONSTRAINT FK_arpay_ProfileDefaults_Profiles REFERENCES arpay.Profiles (ProfileKey),
    FieldKey        NVARCHAR(40)  NOT NULL,
    FieldValue      NVARCHAR(100) NOT NULL CONSTRAINT DF_arpay_ProfileDefaults_Value DEFAULT (N''),
    UserOverridable BIT           NOT NULL CONSTRAINT DF_arpay_ProfileDefaults_Overridable DEFAULT (0),
    UpdatedUtc      DATETIME2     NOT NULL CONSTRAINT DF_arpay_ProfileDefaults_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_arpay_ProfileDefaults PRIMARY KEY (ProfileKey, FieldKey)
);

-- Per-user daily deposit sequence. One row per profile, user and day, so the counter "resets" simply by the date changing.
CREATE TABLE arpay.DepositCounters
(
    ProfileKey  NVARCHAR(40)  NOT NULL CONSTRAINT FK_arpay_DepositCounters_Profiles REFERENCES arpay.Profiles (ProfileKey),
    UserEmail   NVARCHAR(320) NOT NULL,
    CounterDate DATE          NOT NULL,
    LastSeq     INT           NOT NULL CONSTRAINT DF_arpay_DepositCounters_LastSeq DEFAULT (0),
    CONSTRAINT PK_arpay_DepositCounters PRIMARY KEY (ProfileKey, UserEmail, CounterDate)
);

-- A user's own initials for the {initials} token, when the ones derived from their display name are wrong.
CREATE TABLE arpay.UserPrefs
(
    UserEmail  NVARCHAR(320) NOT NULL CONSTRAINT PK_arpay_UserPrefs PRIMARY KEY,
    Initials   NVARCHAR(10)  NULL,
    UpdatedUtc DATETIME2     NOT NULL CONSTRAINT DF_arpay_UserPrefs_UpdatedUtc DEFAULT (SYSUTCDATETIME())
);

-- Remembered "this payer name/account in an email is that P21 customer", filled each time AR confirms a match, so repeat payers resolve instantly.
CREATE TABLE arpay.PayerAliases
(
    ProfileKey    NVARCHAR(40)  NOT NULL CONSTRAINT FK_arpay_PayerAliases_Profiles REFERENCES arpay.Profiles (ProfileKey),
    AliasKey      NVARCHAR(200) NOT NULL,
    CustomerId    BIGINT        NOT NULL,
    CustomerName  NVARCHAR(200) NULL,
    ConfirmedBy   NVARCHAR(320) NOT NULL,
    TimesUsed     INT           NOT NULL CONSTRAINT DF_arpay_PayerAliases_TimesUsed DEFAULT (1),
    CreatedUtc    DATETIME2     NOT NULL CONSTRAINT DF_arpay_PayerAliases_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    LastUsedUtc   DATETIME2     NOT NULL CONSTRAINT DF_arpay_PayerAliases_LastUsedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_arpay_PayerAliases PRIMARY KEY (ProfileKey, AliasKey)
);

-- Every attempt to produce files, with who, from which email, what the model extracted and what was finally written.
-- The filtered unique index below is the double-click / second-person guard: only one live (Pending or Delivered) run per email.
CREATE TABLE arpay.ImportRuns
(
    Id                 BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_arpay_ImportRuns PRIMARY KEY,
    ProfileKey         NVARCHAR(40)   NOT NULL CONSTRAINT FK_arpay_ImportRuns_Profiles REFERENCES arpay.Profiles (ProfileKey),
    UserEmail          NVARCHAR(320)  NOT NULL,
    InternetMessageId  NVARCHAR(500)  NOT NULL,
    PaymentReference   NVARCHAR(100)  NULL,
    CustomerId         BIGINT         NULL,
    TotalAmount        DECIMAL(14,2)  NULL,
    InvoiceCount       INT            NULL,
    DepositNumber      NVARCHAR(40)   NULL,
    Approved           NCHAR(1)       NULL,
    DeliveryMode       NVARCHAR(20)   NOT NULL,
    -- Pending: claimed, files not yet written. Delivered: written/offered for download. Failed: nothing usable was produced. Voided: an admin released it so the email can be processed again.
    Status             NVARCHAR(12)   NOT NULL CONSTRAINT DF_arpay_ImportRuns_Status DEFAULT (N'Pending'),
    HeaderFileName     NVARCHAR(260)  NULL,
    DetailsFileName    NVARCHAR(260)  NULL,
    HeaderSha256       CHAR(64)       NULL,
    DetailsSha256      CHAR(64)       NULL,
    ExtractedJson      NVARCHAR(MAX)  NULL,
    FinalValuesJson    NVARCHAR(MAX)  NULL,
    ErrorDetail        NVARCHAR(2000) NULL,
    VoidedBy           NVARCHAR(320)  NULL,
    VoidReason         NVARCHAR(500)  NULL,
    CreatedUtc         DATETIME2      NOT NULL CONSTRAINT DF_arpay_ImportRuns_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc         DATETIME2      NOT NULL CONSTRAINT DF_arpay_ImportRuns_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_arpay_ImportRuns_Status CHECK (Status IN (N'Pending', N'Delivered', N'Failed', N'Voided'))
);

CREATE UNIQUE INDEX UX_arpay_ImportRuns_LiveMessage
    ON arpay.ImportRuns (ProfileKey, InternetMessageId)
    WHERE Status IN (N'Pending', N'Delivered');

CREATE INDEX IX_arpay_ImportRuns_Reference ON arpay.ImportRuns (ProfileKey, PaymentReference) WHERE PaymentReference IS NOT NULL;
CREATE INDEX IX_arpay_ImportRuns_Created ON arpay.ImportRuns (CreatedUtc DESC);

GO

-- Who may use the tool is an ordinary AIToolbox tool grant; every endpoint enforces it. Disabled until an administrator is ready.
IF NOT EXISTS (SELECT 1 FROM dbo.ToolDefinitions WHERE ToolKey = N'ArPaymentImport')
    INSERT INTO dbo.ToolDefinitions (ToolKey, DisplayName, Description, IsEnabled, AccessMode, CreatedUtc, UpdatedUtc)
    VALUES (N'ArPaymentImport', N'AR Payment Import',
            N'Reads an ACH remittance email in Outlook and prepares the P21 Cash Receipts import files. Grant only Accounts Receivable staff here.',
            0, N'RequiresApproval', SYSUTCDATETIME(), SYSUTCDATETIME());

GO

-- Two disabled starting profiles. Account numbers are deliberately blank: an administrator fills them in (a profile cannot be enabled until the required ones are set).
INSERT INTO arpay.Profiles (ProfileKey, DisplayName, EmailDomains, CompanyId, McpSurface, DeliveryMode, IsEnabled)
VALUES (N'stdair',  N'Standard Air', N'stdair.com',  N'1', N'ar-payments-stdair',  N'Disabled', 0),
       (N'kochair', N'Koch Air',     N'kochair.com', N'1', N'ar-payments-kochair', N'Disabled', 0);

INSERT INTO arpay.ProfileDefaults (ProfileKey, FieldKey, FieldValue, UserOverridable)
SELECT p.ProfileKey, d.FieldKey, d.FieldValue, d.UserOverridable
FROM arpay.Profiles p
CROSS JOIN (VALUES
    (N'PaymentTypeId',            N'8',   0),
    (N'PaymentDescription',       N'ACH', 0),
    (N'TermsAmount',              N'0',   0),
    (N'AllowedAmount',            N'0',   0),
    (N'Period',                   N'',    0),   -- blank = the current month
    (N'Year',                     N'',    0),   -- blank = the current year
    (N'BankNumber',               N'',    1),
    (N'GlBankAccountNumber',      N'',    0),
    (N'ArAccountNumber',          N'',    0),
    (N'TermsAccountNumber',       N'',    0),
    (N'AllowedAccountNumber',     N'',    0),
    (N'Approved',                 N'N',   0),
    (N'CurrencyVarianceAmount',   N'0',   0)
) AS d (FieldKey, FieldValue, UserOverridable);
