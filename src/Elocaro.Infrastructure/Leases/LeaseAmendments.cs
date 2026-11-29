using Elocaro.Application.Common;
using Elocaro.Application.Leases;
using Elocaro.Domain.Common;
using Elocaro.Domain.Leases;
using Elocaro.Infrastructure.Common;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Leases;

internal sealed class LeaseAmendments(ElocaroDbContext db) : ILeaseAmendments
{
    public async Task<IReadOnlyList<LeaseAmendmentRow>> ListAsync(Guid leaseId, CancellationToken cancellationToken = default) =>
        (await db.Set<LeaseAmendment>().AsNoTracking().Where(a => a.LeaseId == leaseId).ToListAsync(cancellationToken))
            .OrderByDescending(a => a.EffectiveOn).ThenByDescending(a => a.CreatedAt)
            .Select(a => new LeaseAmendmentRow(a.Id, a.EffectiveOn, a.Subject, a.Description)).ToList();

    public Task<Result> AddAsync(Guid leaseId, LeaseAmendmentInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            if (!await db.Set<Lease>().AnyAsync(l => l.Id == leaseId, cancellationToken))
            {
                throw new NotFoundException();
            }

            var amendment = new LeaseAmendment(leaseId, input.EffectiveOn ?? throw new RuleViolationException("Bitte angeben, ab wann die Änderung gilt."), input.Subject ?? "", input.Description);
            db.Add(amendment);
            await db.SaveChangesAsync(cancellationToken);
            return amendment.Id;
        });

    public Task<Result> UpdateAsync(Guid amendmentId, LeaseAmendmentInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var amendment = await db.Set<LeaseAmendment>().SingleOrDefaultAsync(a => a.Id == amendmentId, cancellationToken) ?? throw new NotFoundException();
            amendment.Correct(input.EffectiveOn ?? throw new RuleViolationException("Bitte angeben, ab wann die Änderung gilt."), input.Subject ?? "", input.Description);
            await db.SaveChangesAsync(cancellationToken);
            return amendment.Id;
        });

    public Task<Result> DeleteAsync(Guid amendmentId, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var amendment = await db.Set<LeaseAmendment>().SingleOrDefaultAsync(a => a.Id == amendmentId, cancellationToken) ?? throw new NotFoundException();
            db.Remove(amendment);
            await db.SaveChangesAsync(cancellationToken);
            return amendment.LeaseId;
        });
}
