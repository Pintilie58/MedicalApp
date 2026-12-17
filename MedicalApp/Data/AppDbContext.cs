using MedicalApp.Models;
using Microsoft.EntityFrameworkCore;

namespace MedicalApp.Data
{
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        public DbSet<User> Users { get; set; } = null!;
        public DbSet<InterpretationHistory> InterpretationHistories { get; set; } = null!;
        public DbSet<Purchase> Purchases { get; set; } = null!;
        public DbSet<PaymentTransaction> PaymentTransactions { get; set; } = null!;
        public DbSet<PromoCode> PromoCodes { get; set; } = null!;
        public DbSet<PromotionSetting> PromotionSettings { get; set; } = null!;
        public DbSet<CreditPackageSetting> CreditPackageSettings { get; set; } = null!;
        public DbSet<ReferralReward> ReferralRewards { get; set; } = null!;
        public DbSet<AiModelSetting> AiModelSettings { get; set; } = null!;
        public DbSet<AiModelSettingHistory> AiModelSettingHistory { get; set; } = null!;
        public DbSet<Profile> Profiles { get; set; } = null!;
        public DbSet<LoincEntry> LoincDictionary { get; set; } = null!;
        public DbSet<LoincMatchCacheEntry> LoincMatchCache { get; set; } = null!;
        public DbSet<LoincVocabularySnapshot> LoincVocabulary { get; set; } = null!;
        public DbSet<InterpretationJobRecord> InterpretationJobs { get; set; } = null!;
        public DbSet<BulkEmailJob> BulkEmailJobs { get; set; } = null!;
        public DbSet<BulkEmailAttachment> BulkEmailAttachments { get; set; } = null!;
        public DbSet<ClinicBatchClaim> ClinicBatchClaims { get; set; } = null!;
        public DbSet<AiUsageLog> AiUsageLogs { get; set; } = null!;

        // ----- CAM module (Clinici de Analize Medicale) -----
        public DbSet<Clinic> Clinics { get; set; } = null!;
        public DbSet<ClinicPatient> ClinicPatients { get; set; } = null!;
        public DbSet<ClinicAnalysis> ClinicAnalyses { get; set; } = null!;
        public DbSet<ClinicBatchRun> ClinicBatchRuns { get; set; } = null!;
        public DbSet<ClinicBatchError> ClinicBatchErrors { get; set; } = null!;
        public DbSet<ClinicPdfOverride> ClinicPdfOverrides { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<PromotionSetting>(entity =>
            {
                entity.ToTable("PromotionSettings");
                entity.HasIndex(p => p.Module).IsUnique();
            });

            modelBuilder.Entity<CreditPackageSetting>(entity =>
            {
                entity.ToTable("CreditPackageSettings");
                entity.HasIndex(p => p.PackageKey).IsUnique();
                entity.Property(p => p.PackageKey).HasMaxLength(50);
                entity.Property(p => p.PriceEur).HasColumnType("decimal(10,2)");
                entity.Property(p => p.UpdatedAt).HasColumnType("datetime2");
            });

            modelBuilder.Entity<User>(entity =>
            {
                entity.ToTable("Users");
                entity.HasKey(u => u.Email);
                entity.Property(u => u.Email).HasMaxLength(200);
                entity.Property(u => u.Parola).HasMaxLength(255).IsRequired();
                entity.Property(u => u.DataC).HasColumnType("datetime2");
                entity.Property(u => u.LastLoginAt).HasColumnType("datetime2");
                entity.Property(u => u.TotalPaid).HasColumnType("decimal(12,2)");
                entity.Property(u => u.ReferralDiscountUsedAt).HasColumnType("datetime2");
                entity.Property(u => u.ReferralReminderSentAt).HasColumnType("datetime2");
                entity.HasIndex(u => u.ReferralCode).IsUnique().HasFilter("[ReferralCode] IS NOT NULL");
                entity.HasIndex(u => u.ReferredByEmail);
            });

            modelBuilder.Entity<AiModelSetting>(entity =>
            {
                entity.ToTable("AiModelSettings");
                entity.Property(x => x.Id).ValueGeneratedNever();
                entity.Property(x => x.UpdatedAt).HasColumnType("datetime2");
            });
            modelBuilder.Entity<AiModelSettingHistory>(entity =>
            {
                entity.ToTable("AiModelSettingHistory");
                entity.HasIndex(x => x.ChangedAt);
                entity.Property(x => x.ChangedAt).HasColumnType("datetime2");
            });

            modelBuilder.Entity<ReferralReward>(entity =>
            {
                entity.ToTable("ReferralRewards");
                entity.HasIndex(r => r.ReferredEmail).IsUnique();
                entity.HasIndex(r => r.ReferrerEmail);
                entity.Property(r => r.AmountEur).HasColumnType("decimal(10,2)");
                entity.Property(r => r.CreatedAt).HasColumnType("datetime2");
            });

            modelBuilder.Entity<InterpretationHistory>(entity =>
            {
                entity.ToTable("InterpretationHistories");
                entity.HasKey(h => h.Id);

                // Composite indexes for the hot paths (added June 2026 after the
                // query audit). With millions of rows, filtering on UserEmail
                // alone forced SQL Server to read every row of that user — and
                // each row carries the large RawJsonResult column.
                // The standalone IX on UserEmail was dropped: UserEmail is the
                // leading column of the indexes below, so SQL Server uses them
                // for the same filter and we stop paying for a 4th write per row.
                //   1) profile archive + charts + comparisons. CreatedAt is part
                //      of the key (descending) because every one of those screens
                //      ends with ORDER BY CreatedAt DESC — without it SQL Server
                //      sorted the whole archive of the profile on each page view.
                entity.HasIndex(h => new { h.UserEmail, h.ProfileId, h.Status, h.CreatedAt })
                      .IsDescending(false, false, false, true)
                      .HasDatabaseName("IX_InterpretationHistories_User_Profile_Status");
                //   2) "have I already interpreted this exact PDF?" on every upload
                entity.HasIndex(h => new { h.UserEmail, h.PdfSha256 })
                      .HasDatabaseName("IX_InterpretationHistories_User_PdfSha256");
                //   3) the job pill polls "my newest row" every 6-30 s per logged-in
                //      user — by far the most frequent query in the app. Covering
                //      (Status is carried in the leaf) so the poll never touches the
                //      table itself, where RawJsonResult lives.
                entity.HasIndex(h => new { h.UserEmail, h.Id })
                      .IsDescending(false, true)
                      .IncludeProperties(h => h.Status)
                      .HasDatabaseName("IX_InterpretationHistories_User_Id_Desc");
                //   4) global status scans: the admin queue widget and the start-up
                //      orphan sweep count Status == "processing", and the ETA reads
                //      the last 20 successful durations.
                entity.HasIndex(h => new { h.Status, h.Id })
                      .IsDescending(false, true)
                      .IncludeProperties(h => h.DurationMs)
                      .HasDatabaseName("IX_InterpretationHistories_Status_Id_Desc");
                //   5) "interpretations per profile" on the profiles list — filters
                //      by a set of ProfileIds without the user's email.
                entity.HasIndex(h => new { h.ProfileId, h.Status })
                      .HasDatabaseName("IX_InterpretationHistories_Profile_Status");
                entity.Property(h => h.CreatedAt).HasColumnType("datetime2");
            });

            modelBuilder.Entity<PaymentTransaction>(entity =>
            {
                entity.ToTable("PaymentTransactions");
                entity.HasKey(t => t.Id);
                entity.HasIndex(t => t.SessionId).IsUnique();
                entity.HasIndex(t => t.UserEmail);
                entity.Property(t => t.AmountEur).HasColumnType("decimal(18,2)");
                entity.Property(t => t.CreatedAt).HasColumnType("datetime2");
                entity.Property(t => t.PaidAt).HasColumnType("datetime2");
                entity.Property(t => t.RowVersion).IsRowVersion();
            });

            modelBuilder.Entity<Purchase>(entity =>
            {
                entity.ToTable("Purchases");
                entity.HasKey(p => p.Id);
                entity.HasIndex(p => p.UserEmail);
                // Every revenue figure on the admin dashboard is "since <date>":
                // sum(AmountEur) / count / group by day. Carrying AmountEur in the
                // index leaf makes those queries index-only.
                entity.HasIndex(p => p.PurchasedAt)
                      .IncludeProperties(p => p.AmountEur);
                entity.Property(p => p.PurchasedAt).HasColumnType("datetime2");
                entity.Property(p => p.AmountEur).HasColumnType("decimal(10,2)");
            });

            modelBuilder.Entity<PromoCode>(entity =>
            {
                entity.ToTable("PromoCodes");
                entity.HasKey(p => p.Id);
                entity.HasIndex(p => p.Code).IsUnique();
                entity.Property(p => p.Code).HasMaxLength(50);
                entity.Property(p => p.ValidFrom).HasColumnType("datetime2");
                entity.Property(p => p.ValidUntil).HasColumnType("datetime2");
                entity.Property(p => p.CreatedAt).HasColumnType("datetime2");
            });

            modelBuilder.Entity<Profile>(entity =>
            {
                entity.ToTable("Profiles");
                entity.HasKey(p => p.Id);
                entity.Property(p => p.UserEmail).HasMaxLength(200).IsRequired();
                entity.Property(p => p.Name).HasMaxLength(100).IsRequired();
                entity.Property(p => p.CreatedAt).HasColumnType("datetime2");
                entity.HasIndex(p => new { p.UserEmail, p.Name }).IsUnique();
                entity.HasIndex(p => p.UserEmail);
            });

            modelBuilder.Entity<LoincEntry>(entity =>
            {
                entity.ToTable("LoincDictionary");
                entity.HasKey(e => e.LoincCode);
                entity.Property(e => e.LoincCode).HasMaxLength(20);
                entity.Property(e => e.LongCommonName).HasMaxLength(500).IsRequired();
                entity.Property(e => e.OrderObs).HasMaxLength(20);
                // AliasesJson and TranslationsJson stay as nvarchar(max); populated later.
                entity.Property(e => e.ImportedAt).HasColumnType("datetime2");
                // Speed up future "find by common-name substring" admin searches.
                entity.HasIndex(e => e.LongCommonName);
            });

            // ===== Persistent LOINC match cache =====
            // Remembers "this analyte name + unit + source context -> this
            // LOINC code" so the Python matcher is only asked about names it
            // has never seen. Global by design (a validated mapping is the same
            // for every user).
            modelBuilder.Entity<LoincMatchCacheEntry>(entity =>
            {
                entity.ToTable("LoincMatchCache");
                entity.HasKey(e => e.CacheKey);
                entity.Property(e => e.CacheKey).HasMaxLength(64);
                entity.Property(e => e.KeyMaterial).HasMaxLength(1000);
                entity.Property(e => e.TestName).HasMaxLength(500);
                entity.Property(e => e.Unit).HasMaxLength(64);
                entity.Property(e => e.PipelineVersion).HasMaxLength(20);
                entity.Property(e => e.LoincCode).HasMaxLength(20);
                entity.Property(e => e.LongName).HasMaxLength(500);
                entity.Property(e => e.LoincClass).HasMaxLength(20);
                entity.Property(e => e.LoincSource).HasMaxLength(20);
                entity.Property(e => e.CreatedAt).HasColumnType("datetime2");
                entity.Property(e => e.LastUsedAt).HasColumnType("datetime2");
                // Admin views: "which mappings do we know for this version?"
                entity.HasIndex(e => e.PipelineVersion);
            });

            // Durable side of the B2C queue: the job survives restarts and can
            // be picked up by a sibling instance.
            modelBuilder.Entity<InterpretationJobRecord>(entity =>
            {
                entity.ToTable("InterpretationJobs");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.HistoryId).IsUnique();
                entity.HasIndex(e => new { e.Status, e.EnqueuedAt });
                entity.Property(e => e.EnqueuedAt).HasColumnType("datetime2");
                entity.Property(e => e.StartedAt).HasColumnType("datetime2");
                entity.Property(e => e.LeaseUntil).HasColumnType("datetime2");
            });

            // Durable copy of the matcher's specimen/method vocabulary, so cache
            // keys remain reproducible while the Python service is unreachable.
            modelBuilder.Entity<LoincVocabularySnapshot>(entity =>
            {
                entity.ToTable("LoincVocabulary");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.FetchedAt).HasColumnType("datetime2");
            });

            // ===== CAM batch claims (the lock of the batch queue) =====
            // One row per batch being processed. The primary key IS the lock:
            // two instances cannot insert the same BatchRunId.
            modelBuilder.Entity<ClinicBatchClaim>(entity =>
            {
                entity.ToTable("ClinicBatchClaims");
                entity.HasKey(c => c.BatchRunId);
                entity.Property(c => c.BatchRunId).ValueGeneratedNever();
                entity.Property(c => c.LeaseUntil).HasColumnType("datetime2");
                entity.Property(c => c.ClaimedAt).HasColumnType("datetime2");
                entity.HasIndex(c => c.LeaseUntil).HasDatabaseName("IX_ClinicBatchClaims_LeaseUntil");
            });

            // ===== Bulk email jobs (admin "send to everybody", queued) =====
            modelBuilder.Entity<BulkEmailJob>(entity =>
            {
                entity.ToTable("BulkEmailJobs");
                entity.HasKey(j => j.Id);
                entity.Property(j => j.CreatedAt).HasColumnType("datetime2");
                entity.Property(j => j.FinishedAt).HasColumnType("datetime2");
                entity.Property(j => j.LeaseUntil).HasColumnType("datetime2");
                // The worker looks for "what can I claim?" — status first.
                entity.HasIndex(j => new { j.Status, j.CreatedAt })
                      .HasDatabaseName("IX_BulkEmailJobs_Status_CreatedAt");
            });
            modelBuilder.Entity<BulkEmailAttachment>(entity =>
            {
                entity.ToTable("BulkEmailAttachments");
                entity.HasIndex(a => a.JobId);
            });

            // ===== AI usage log (separate from InterpretationHistories) =====
            // Every dashboard query starts with "CreatedAt >= last 30 days" and
            // then groups by Source / ModelUsed / Status, so ONE composite index
            // starting with CreatedAt serves all of them. The old standalone
            // indexes on Status and Source were never used as a leading column
            // (nothing filters on them alone) and only slowed the write that
            // happens after every Gemini call — they were dropped.
            modelBuilder.Entity<AiUsageLog>(entity =>
            {
                entity.ToTable("AiUsageLogs");
                entity.HasKey(a => a.Id);
                entity.Property(a => a.CreatedAt).HasColumnType("datetime2");
                entity.HasIndex(a => new { a.CreatedAt, a.Status })
                      .IncludeProperties(a => new { a.Source, a.ModelUsed, a.InputTokens, a.OutputTokens })
                      .HasDatabaseName("IX_AiUsageLogs_CreatedAt_Status");
            });

            // ===== CAM module entities =====
            modelBuilder.Entity<Clinic>(entity =>
            {
                entity.ToTable("Clinics");
                entity.HasKey(c => c.Id);
                entity.Property(c => c.UserEmail).HasMaxLength(200).IsRequired();
                entity.HasIndex(c => c.UserEmail).IsUnique();
                entity.Property(c => c.CreatedAt).HasColumnType("datetime2");
                entity.Property(c => c.FoldersCreatedAt).HasColumnType("datetime2");
            });

            modelBuilder.Entity<ClinicPatient>(entity =>
            {
                entity.ToTable("ClinicPatients");
                entity.HasKey(p => p.Id);
                // Lookup key: (clinic, normalized name, email). Two distinct
                // patients with identical names but different emails are OK;
                // same person re-uploaded is the SAME row (one patient, many
                // analyses).
                entity.HasIndex(p => new { p.ClinicId, p.NameKey, p.Email }).IsUnique();
                entity.Property(p => p.CreatedAt).HasColumnType("datetime2");
            });

            modelBuilder.Entity<ClinicAnalysis>(entity =>
            {
                entity.ToTable("ClinicAnalyses");
                entity.HasKey(a => a.Id);
                entity.HasIndex(a => a.PatientId);
                // B2B comparisons filter on BOTH columns at once (all analyses of
                // one patient inside one clinic) — a composite index serves that
                // in a single seek instead of intersecting two indexes. The
                // standalone IX on ClinicId was dropped: it is the leading column
                // of both composites below.
                entity.HasIndex(a => new { a.ClinicId, a.PatientId })
                      .HasDatabaseName("IX_ClinicAnalyses_Clinic_Patient");
                // CAM dashboard: "how many distinct patients in this period?"
                entity.HasIndex(a => new { a.ClinicId, a.ProcessedAt })
                      .IncludeProperties(a => a.PatientId)
                      .HasDatabaseName("IX_ClinicAnalyses_Clinic_ProcessedAt");
                entity.Property(a => a.ProcessedAt).HasColumnType("datetime2");
                entity.Property(a => a.SamplingDate).HasColumnType("datetime2");
                // Duplicate-PDF guard: one seek per file before any AI call.
                entity.HasIndex(a => new { a.ClinicId, a.PdfSha256 })
                      .HasDatabaseName("IX_ClinicAnalyses_Clinic_PdfSha256");
            });

            modelBuilder.Entity<ClinicBatchRun>(entity =>
            {
                entity.ToTable("ClinicBatchRuns");
                entity.HasKey(b => b.Id);
                entity.HasIndex(b => b.ClinicId);
                entity.Property(b => b.StartedAt).HasColumnType("datetime2");
                entity.Property(b => b.FinishedAt).HasColumnType("datetime2");
            });

            modelBuilder.Entity<ClinicBatchError>(entity =>
            {
                entity.ToTable("ClinicBatchErrors");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.BatchRunId);
                entity.Property(e => e.OccurredAt).HasColumnType("datetime2");
            });

            modelBuilder.Entity<ClinicPdfOverride>(entity =>
            {
                entity.ToTable("ClinicPdfOverrides");
                entity.HasKey(o => o.Id);
                // One override row per (clinic, file) — re-editing the same
                // row replaces the previous value.
                entity.HasIndex(o => new { o.ClinicId, o.FileName }).IsUnique();
                entity.Property(o => o.CreatedAt).HasColumnType("datetime2");
            });
        }
    }
}
