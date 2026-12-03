using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Payment.Domain.Calendar;
using Payment.Domain.Obligations;
using Payment.Domain.Partners;
using Payment.Domain.Schedules;

namespace Payment.Application.Persistence.Configurations;

internal sealed class BankHolidayConfiguration : IEntityTypeConfiguration<BankHoliday>
{
    public void Configure(EntityTypeBuilder<BankHoliday> builder)
    {
        builder.ToTable("BankHolidays");
        builder.HasKey(h => h.Date);
        builder.Property(h => h.Name).HasMaxLength(BankHoliday.MaxNameLength).IsRequired();
        builder.HasData(BankHolidaySeed.Holidays);
    }
}

internal sealed class PaymentScheduleConfiguration : IEntityTypeConfiguration<PaymentSchedule>
{
    public void Configure(EntityTypeBuilder<PaymentSchedule> builder)
    {
        builder.ToTable("PaymentSchedules");
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.HasOne<Obligation>().WithMany().HasForeignKey(s => s.ObligationId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Partner>().WithMany().HasForeignKey(s => s.PartnerId).OnDelete(DeleteBehavior.Restrict);
        builder
            .HasOne<Operator>()
            .WithMany()
            .HasForeignKey(s => s.CreatedByOperatorId)
            .OnDelete(DeleteBehavior.Restrict);
        // One schedule per obligation: decided by the index, not by a check (ADR 0014).
        builder.HasIndex(s => s.ObligationId).IsUnique();
        // Foreign-key indexes of a low-volume table, kept as the EF convention made them (ADR 0020).
        builder.HasIndex(s => s.PartnerId);
        builder.HasIndex(s => s.CreatedByOperatorId);
        builder.Ignore(s => s.PlannedAmount);
        builder.HasMany(s => s.Instalments).WithOne().HasForeignKey(i => i.ScheduleId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(s => s.Instalments).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class ScheduledInstalmentConfiguration : IEntityTypeConfiguration<ScheduledInstalment>
{
    public const string CheckAmountPositive = "CK_ScheduledInstalments_Amount_Positive";

    public void Configure(EntityTypeBuilder<ScheduledInstalment> builder)
    {
        builder.ToTable("ScheduledInstalments", table => table.HasCheckConstraint(CheckAmountPositive, "[Amount] > 0"));
        builder.Property(i => i.Id).ValueGeneratedNever();
        // Optimistic concurrency (ADR 0017): a concurrency token too, so even a write that skipped the If-Match
        // check could not overwrite a newer row.
        builder.Property(i => i.Version).IsRowVersion();
        builder
            .HasOne<Operator>()
            .WithMany()
            .HasForeignKey(i => i.UpdatedByOperatorId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(i => new { i.ScheduleId, i.Sequence }).IsUnique();
        // Foreign-key indexes of a low-volume table, kept as the EF convention made them (ADR 0020).
        builder.HasIndex(i => i.UpdatedByOperatorId);
    }
}
