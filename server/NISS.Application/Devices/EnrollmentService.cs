using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NISS.Application.Abstractions;
using NISS.Application.Audit;
using NISS.Application.Common;
using NISS.Application.Health;
using NISS.Application.Live;
using NISS.Application.Policies;
using NISS.Domain.Entities;
using NISS.Monitor.Protocol;

namespace NISS.Application.Devices;

/// <summary>Device enrollment and enrollment-token administration.</summary>
public interface IEnrollmentService
{
    /// <summary>Consumes a one-time token, creates or re-enrolls the device and returns a fresh secret (shown once).</summary>
    Task<EnrollResponse> EnrollAsync(EnrollRequest request, CancellationToken ct);

    /// <summary>Employees eligible for self-service enrollment (active, with no non-revoked device yet). Shown in the installer dropdown.</summary>
    Task<IReadOnlyList<SelfEnrollEmployee>> ListSelfEnrollableAsync(CancellationToken ct);

    /// <summary>Self-service enrollment: binds a new device to the employee the user picked. No one-time token (authorized upstream by the site key).</summary>
    Task<EnrollResponse> SelfEnrollAsync(SelfEnrollRequest request, CancellationToken ct);

    Task<EnrollmentTokenDto> CreateTokenAsync(EnrollmentTokenRequest request, CancellationToken ct);
    Task<IReadOnlyList<EnrollmentTokenDto>> ListTokensAsync(CancellationToken ct);
    Task DeleteTokenAsync(Guid id, CancellationToken ct);
}

internal sealed class EnrollmentService(
    IAppDbContext db, ISecretHasher hasher, IDeviceNumberSequence sequence, IPolicyService policies, TimeProvider clock,
    IAuditService audit, ICurrentUser user, ILiveStateService live, ILogger<EnrollmentService> log) : IEnrollmentService
{
    private const string TokenPrefix = "enr_";

    public async Task<EnrollResponse> EnrollAsync(EnrollRequest request, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var hash = hasher.Hash(request.EnrollmentToken.Trim());

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Atomic single-use consumption: only one caller can flip used_at from null.
        var token = await db.EnrollmentTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (token is null || token.UsedAt is not null || (token.ExpiresAt is not null && token.ExpiresAt <= now))
        {
            log.LogWarning("Enrollment refused: token unknown, used or expired (host {Hostname})", request.Hostname);
            throw new UnauthorizedAppException("The enrollment token is invalid, expired or already used.");
        }
        var consumed = await db.EnrollmentTokens
            .Where(t => t.Id == token.Id && t.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, now), ct);
        if (consumed != 1) throw new UnauthorizedAppException("The enrollment token is invalid, expired or already used.");

        var machineGuid = string.IsNullOrWhiteSpace(request.MachineGuid) ? null : request.MachineGuid.Trim();
        Device? device = null;
        var reEnroll = false;
        if (token.BoundDeviceId is { } bound)
        {
            device = await db.Devices.FirstOrDefaultAsync(d => d.Id == bound, ct) ?? throw new ConflictException("The device this token was issued for no longer exists.");
            reEnroll = true;
        }
        else if (machineGuid is not null)
        {
            device = await db.Devices.FirstOrDefaultAsync(d => d.MachineGuid == machineGuid, ct);
            if (device is not null)
            {
                if (device.Status is DeviceHealth.Revoked or DeviceHealth.Disabled)
                    throw new ForbiddenException($"Device {device.DeviceCode} is {device.Status}; an administrator must issue a re-enroll token for it.");
                reEnroll = true;
            }
        }

        var employee = await ResolveEmployeeAsync(token.EmployeeCode ?? request.EmployeeId, now, ct);

        var info = new EnrollInfo(request.Hostname, machineGuid, request.MachineSerial, request.Manufacturer, request.Model, request.OsVersion, request.AgentVersion, request.WindowsUsername);
        var (dev, secret) = await ApplyEnrollAsync(device, reEnroll, employee, info, token, now, ct);
        await tx.CommitAsync(ct);

        await live.PublishAsync(dev.Id, ct);
        var policy = await policies.GetEffectiveAsync(dev.DeviceCode, employee?.Department, ct);
        log.LogInformation("Device {DeviceCode} {Action}", dev.DeviceCode, reEnroll ? "re-enrolled" : "enrolled");
        return new EnrollResponse(dev.DeviceCode, secret, employee?.EmployeeCode, now, policy);
    }

    public async Task<IReadOnlyList<SelfEnrollEmployee>> ListSelfEnrollableAsync(CancellationToken ct)
    {
        // Employees already tied to a live (non-revoked) device are hidden so the dropdown only offers people still to be set up.
        var taken = db.Devices.Where(d => d.EmployeeId != null && d.Status != DeviceHealth.Revoked).Select(d => d.EmployeeId!.Value);
        return await db.Employees.AsNoTracking()
            .Where(e => e.Active && !e.IsGhost && !taken.Contains(e.Id))
            .OrderBy(e => e.FullName)
            .Select(e => new SelfEnrollEmployee(e.Id.ToString(), e.FullName, e.EmployeeCode, e.Department))
            .ToListAsync(ct);
    }

    public async Task<EnrollResponse> SelfEnrollAsync(SelfEnrollRequest request, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (!Guid.TryParse(request.EmployeeId, out var empId))
            throw new UnauthorizedAppException("The selected employee is not valid.");
        var employee = await db.Employees.FirstOrDefaultAsync(e => e.Id == empId && e.Active && !e.IsGhost, ct)
            ?? throw new NotFoundException("The selected employee no longer exists.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var machineGuid = string.IsNullOrWhiteSpace(request.MachineGuid) ? null : request.MachineGuid.Trim();
        Device? device = null;
        var reEnroll = false;
        if (machineGuid is not null)
        {
            device = await db.Devices.FirstOrDefaultAsync(d => d.MachineGuid == machineGuid, ct);
            if (device is not null)
            {
                if (device.Status is DeviceHealth.Revoked or DeviceHealth.Disabled)
                    throw new ForbiddenException($"Device {device.DeviceCode} is {device.Status}; an administrator must re-enroll it.");
                reEnroll = true;
            }
        }
        // Same rule as the dropdown: refuse a second device for someone already set up on a different machine.
        if (!reEnroll && await db.Devices.AnyAsync(d => d.EmployeeId == empId && d.Status != DeviceHealth.Revoked, ct))
            throw new ConflictException($"{employee.FullName} already has a device set up. Ask your administrator to re-enroll it.");

        var info = new EnrollInfo(request.Hostname, machineGuid, request.MachineSerial, request.Manufacturer, request.Model, request.OsVersion, request.AgentVersion, request.WindowsUsername);
        var (dev, secret) = await ApplyEnrollAsync(device, reEnroll, employee, info, token: null, now, ct);
        await tx.CommitAsync(ct);

        await live.PublishAsync(dev.Id, ct);
        var policy = await policies.GetEffectiveAsync(dev.DeviceCode, employee.Department, ct);
        log.LogInformation("Device {DeviceCode} self-enrolled for {Employee}", dev.DeviceCode, employee.EmployeeCode);
        return new EnrollResponse(dev.DeviceCode, secret, employee.EmployeeCode, now, policy);
    }

    /// <summary>Common request fields shared by token and self-service enrollment.</summary>
    private sealed record EnrollInfo(
        string Hostname, string? MachineGuid, string? MachineSerial, string? Manufacturer, string? Model,
        string? OsVersion, string AgentVersion, string? WindowsUsername);

    /// <summary>
    /// Creates the device if needed, rotates its secret, maps it to the employee and records the audit entry.
    /// Shared by <see cref="EnrollAsync"/> and <see cref="SelfEnrollAsync"/> so both produce an identical device state.
    /// The caller owns the surrounding transaction and the live/policy publish.
    /// </summary>
    private async Task<(Device Device, string Secret)> ApplyEnrollAsync(
        Device? device, bool reEnroll, Employee? employee, EnrollInfo r, EnrollmentToken? token, DateTimeOffset now, CancellationToken ct)
    {
        if (device is null)
        {
            var n = await sequence.NextAsync(ct);
            device = new Device { Id = Guid.NewGuid(), DeviceCode = $"PC-{n:000}", CreatedAt = now, Status = DeviceHealth.Pending };
            db.Devices.Add(device);
            db.AgentStatuses.Add(new AgentStatus { DeviceId = device.Id, LiveUpdatedAt = DateTimeOffset.UnixEpoch, UpdatedAt = now });
        }

        var secret = hasher.GenerateSecret();
        device.Hostname = Text.Trunc(r.Hostname.Trim(), 255)!;
        device.MachineGuid = r.MachineGuid ?? device.MachineGuid;
        device.MachineSerial = Text.Trunc(r.MachineSerial, 128) ?? device.MachineSerial;
        device.Manufacturer = Text.Trunc(r.Manufacturer, 128) ?? device.Manufacturer;
        device.Model = Text.Trunc(r.Model, 128) ?? device.Model;
        device.Os = Text.Trunc(r.OsVersion, 256) ?? device.Os;
        device.OsVersion = Text.Trunc(r.OsVersion, 256) ?? device.OsVersion;
        device.AgentVersion = Text.Trunc(r.AgentVersion, 64) ?? "";
        device.EmployeeId = employee?.Id ?? device.EmployeeId;
        if (employee is not null) device.IsGhost = employee.IsGhost;
        device.SecretHash = hasher.Hash(secret);
        device.SecretRotatedAt = now;
        device.ServiceStoppedAt = null;
        device.Status = DeviceHealth.Pending;
        device.LastSeen = null;
        device.UpdatedAt = now;
        if (token is not null) token.UsedByDeviceId = device.Id;

        var windowsUser = Text.Trunc(r.WindowsUsername?.Trim(), 256);
        if (!string.IsNullOrEmpty(windowsUser))
        {
            var existing = await db.DeviceUsers.FirstOrDefaultAsync(u => u.DeviceId == device.Id && u.WindowsUsername.ToLower() == windowsUser.ToLower(), ct);
            if (existing is null)
                db.DeviceUsers.Add(new DeviceUser { Id = Guid.NewGuid(), DeviceId = device.Id, WindowsUsername = windowsUser, EmployeeId = device.EmployeeId, FirstSeen = now, LastSeen = now });
            else { existing.LastSeen = now; existing.EmployeeId ??= device.EmployeeId; }
        }

        audit.Record(AuditActions.DeviceEnrolled, device.DeviceCode,
            $"{(reEnroll ? "re-enrolled" : "enrolled")} host {device.Hostname}; employee {employee?.EmployeeCode ?? "-"}");
        await db.SaveChangesAsync(ct);
        return (device, secret);
    }

    private async Task<Employee?> ResolveEmployeeAsync(string? code, DateTimeOffset now, CancellationToken ct)
    {
        code = code?.Trim();
        if (string.IsNullOrEmpty(code)) return null;
        var employee = await db.Employees.FirstOrDefaultAsync(e => e.EmployeeCode.ToLower() == code.ToLower(), ct);
        if (employee is not null) return employee;
        employee = new Employee { Id = Guid.NewGuid(), EmployeeCode = code, FullName = code, Active = true, CreatedAt = now, UpdatedAt = now };
        db.Employees.Add(employee);   // placeholder, an admin can complete the profile later
        return employee;
    }

    public async Task<EnrollmentTokenDto> CreateTokenAsync(EnrollmentTokenRequest request, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        Guid? deviceId = null;
        string? deviceCode = null;
        if (!string.IsNullOrWhiteSpace(request.EmployeeCode) && user.Role != Roles.Supreme)
        {
            var employeeCode = request.EmployeeCode.Trim().ToLower();
            var hidden = await db.Employees.IgnoreQueryFilters()
                .AnyAsync(e => e.EmployeeCode.ToLower() == employeeCode && e.IsGhost, ct);
            if (hidden) throw new NotFoundException("Employee not found.");
        }
        if (!string.IsNullOrWhiteSpace(request.DeviceId))
        {
            var code = request.DeviceId.Trim();
            var d = await db.Devices.AsNoTracking().Where(x => x.DeviceCode == code).Select(x => new { x.Id, x.DeviceCode }).FirstOrDefaultAsync(ct)
                ?? throw new NotFoundException($"Device {code} not found.");
            deviceId = d.Id; deviceCode = d.DeviceCode;
        }

        var raw = TokenPrefix + hasher.GenerateSecret();
        var row = new EnrollmentToken
        {
            Id = Guid.NewGuid(), TokenHash = hasher.Hash(raw), EmployeeCode = string.IsNullOrWhiteSpace(request.EmployeeCode) ? null : request.EmployeeCode.Trim(),
            BoundDeviceId = deviceId, ExpiresAt = request.ExpiresInHours > 0 ? now.AddHours(request.ExpiresInHours) : null, Note = Text.Trunc(request.Note, 500),
            CreatedBy = user.Username, CreatedAt = now,
        };
        db.EnrollmentTokens.Add(row);
        audit.Record(AuditActions.EnrollmentTokenCreated, deviceCode ?? row.EmployeeCode, row.ExpiresAt is { } exp ? $"expires {exp:u}" : "never expires");
        await db.SaveChangesAsync(ct);
        return ToDto(row, raw, deviceCode, null);
    }

    public async Task<IReadOnlyList<EnrollmentTokenDto>> ListTokensAsync(CancellationToken ct)
    {
        var rows = await db.EnrollmentTokens.AsNoTracking().OrderByDescending(t => t.CreatedAt).Take(200).ToListAsync(ct);
        var ids = rows.SelectMany(r => new[] { r.BoundDeviceId, r.UsedByDeviceId }).Where(i => i != null).Select(i => i!.Value).Distinct().ToList();
        var codes = await db.Devices.AsNoTracking().Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.DeviceCode, ct);
        string? Code(Guid? id) => id is { } g && codes.TryGetValue(g, out var c) ? c : null;
        return rows.Select(r => ToDto(r, null, Code(r.BoundDeviceId), Code(r.UsedByDeviceId))).ToList();
    }

    public async Task DeleteTokenAsync(Guid id, CancellationToken ct)
    {
        var row = await db.EnrollmentTokens.FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new NotFoundException("Enrollment token not found.");
        db.EnrollmentTokens.Remove(row);
        audit.Record(AuditActions.EnrollmentTokenDeleted, id.ToString(), row.EmployeeCode);
        await db.SaveChangesAsync(ct);
    }

    internal static EnrollmentTokenDto ToDto(EnrollmentToken t, string? rawToken, string? boundDeviceCode, string? usedByCode) =>
        new(t.Id, rawToken, t.EmployeeCode, boundDeviceCode, t.ExpiresAt, t.UsedAt, usedByCode, t.Note, t.CreatedAt);
}
