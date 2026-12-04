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

COMMIT;
GO

