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

COMMIT;
GO

