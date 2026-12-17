BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261204161130_AddCreditPackageSettings'
)
BEGIN
    ALTER TABLE [PaymentTransactions] ADD [Credits] int NOT NULL DEFAULT 0;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261204161130_AddCreditPackageSettings'
)
BEGIN
    CREATE TABLE [CreditPackageSettings] (
        [Id] int NOT NULL IDENTITY,
        [PackageKey] nvarchar(50) NOT NULL,
        [PriceEur] decimal(10,2) NOT NULL,
        [Credits] int NOT NULL,
        [IsActive] bit NOT NULL,
        [UpdatedAt] datetime2 NOT NULL,
        [UpdatedBy] nvarchar(max) NULL,
        CONSTRAINT [PK_CreditPackageSettings] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261204161130_AddCreditPackageSettings'
)
BEGIN
    CREATE UNIQUE INDEX [IX_CreditPackageSettings_PackageKey] ON [CreditPackageSettings] ([PackageKey]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261204161130_AddCreditPackageSettings'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261204161130_AddCreditPackageSettings', N'9.0.0');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205225421_AddReferralProgram'
)
BEGIN
    ALTER TABLE [Users] ADD [ReferralCode] nvarchar(12) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205225421_AddReferralProgram'
)
BEGIN
    ALTER TABLE [Users] ADD [ReferralDiscountUsedAt] datetime2 NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205225421_AddReferralProgram'
)
BEGIN
    ALTER TABLE [Users] ADD [ReferredByEmail] nvarchar(200) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205225421_AddReferralProgram'
)
BEGIN
    CREATE TABLE [ReferralRewards] (
        [Id] int NOT NULL IDENTITY,
        [ReferrerEmail] nvarchar(200) NOT NULL,
        [ReferredEmail] nvarchar(200) NOT NULL,
        [PackageKey] nvarchar(50) NULL,
        [AmountEur] decimal(10,2) NOT NULL,
        [CreditsPurchased] int NOT NULL,
        [BonusCredits] int NOT NULL,
        [Status] nvarchar(30) NOT NULL,
        [ProviderReference] nvarchar(120) NULL,
        [CardFingerprint] nvarchar(64) NULL,
        [CreatedAt] datetime2 NOT NULL,
        CONSTRAINT [PK_ReferralRewards] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205225421_AddReferralProgram'
)
BEGIN
    EXEC(N'CREATE UNIQUE INDEX [IX_Users_ReferralCode] ON [Users] ([ReferralCode]) WHERE [ReferralCode] IS NOT NULL');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205225421_AddReferralProgram'
)
BEGIN
    CREATE INDEX [IX_Users_ReferredByEmail] ON [Users] ([ReferredByEmail]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205225421_AddReferralProgram'
)
BEGIN
    CREATE UNIQUE INDEX [IX_ReferralRewards_ReferredEmail] ON [ReferralRewards] ([ReferredEmail]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205225421_AddReferralProgram'
)
BEGIN
    CREATE INDEX [IX_ReferralRewards_ReferrerEmail] ON [ReferralRewards] ([ReferrerEmail]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261205225421_AddReferralProgram'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261205225421_AddReferralProgram', N'9.0.0');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206143519_AddReferralReminder'
)
BEGIN
    ALTER TABLE [Users] ADD [ReferralReminderSentAt] datetime2 NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206143519_AddReferralReminder'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261206143519_AddReferralReminder', N'9.0.0');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261207211638_AddAiModelSettings'
)
BEGIN
    CREATE TABLE [AiModelSettingHistory] (
        [Id] int NOT NULL IDENTITY,
        [ChangedAt] datetime2 NOT NULL,
        [ChangedBy] nvarchar(200) NULL,
        [Action] nvarchar(40) NOT NULL,
        [MainModel] nvarchar(80) NULL,
        [FallbackModel] nvarchar(80) NULL,
        [SecondaryFallbackModel] nvarchar(80) NULL,
        [BlockedModels] nvarchar(1000) NULL,
        [ThinkingLevel] nvarchar(10) NULL,
        [TimeoutSeconds] int NULL,
        CONSTRAINT [PK_AiModelSettingHistory] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261207211638_AddAiModelSettings'
)
BEGIN
    CREATE TABLE [AiModelSettings] (
        [Id] int NOT NULL,
        [MainModel] nvarchar(80) NULL,
        [FallbackModel] nvarchar(80) NULL,
        [SecondaryFallbackModel] nvarchar(80) NULL,
        [BlockedModels] nvarchar(1000) NULL,
        [ThinkingLevel] nvarchar(10) NULL,
        [TimeoutSeconds] int NULL,
        [UpdatedAt] datetime2 NOT NULL,
        [UpdatedBy] nvarchar(200) NULL,
        CONSTRAINT [PK_AiModelSettings] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261207211638_AddAiModelSettings'
)
BEGIN
    CREATE INDEX [IX_AiModelSettingHistory_ChangedAt] ON [AiModelSettingHistory] ([ChangedAt]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261207211638_AddAiModelSettings'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261207211638_AddAiModelSettings', N'9.0.0');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261214151906_AddOverridePatientLink'
)
BEGIN
    ALTER TABLE [ClinicPdfOverrides] ADD [ClinicPatientId] int NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261214151906_AddOverridePatientLink'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261214151906_AddOverridePatientLink', N'9.0.0');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261217233906_AddBulkEmailSelectAndAttachments'
)
BEGIN
    ALTER TABLE [BulkEmailJobs] ADD [SelectedEmails] nvarchar(max) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261217233906_AddBulkEmailSelectAndAttachments'
)
BEGIN
    CREATE TABLE [BulkEmailAttachments] (
        [Id] int NOT NULL IDENTITY,
        [JobId] int NOT NULL,
        [FileName] nvarchar(200) NOT NULL,
        [ContentType] nvarchar(100) NOT NULL,
        [Content] varbinary(max) NOT NULL,
        CONSTRAINT [PK_BulkEmailAttachments] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261217233906_AddBulkEmailSelectAndAttachments'
)
BEGIN
    CREATE INDEX [IX_BulkEmailAttachments_JobId] ON [BulkEmailAttachments] ([JobId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261217233906_AddBulkEmailSelectAndAttachments'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261217233906_AddBulkEmailSelectAndAttachments', N'9.0.0');
END;

COMMIT;
GO

