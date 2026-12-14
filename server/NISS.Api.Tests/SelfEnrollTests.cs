using System.Net;
using System.Net.Http.Json;
using NISS.Api.Tests.Infrastructure;
using NISS.Monitor.Protocol;

namespace NISS.Api.Tests;

/// <summary>Self-service enrollment: the site-key gate, the "no device yet" employee list, and binding a device to the chosen employee.</summary>
[Collection(ApiCollection.Name)]
public sealed class SelfEnrollTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const string Employees = "/api/v1/enrollment/self/employees";
    private const string Enroll = "/api/v1/enrollment/self";

    private async Task<HttpResponseMessage> ListAsync(string? key)
    {
        using var client = factory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, Employees);
        if (key is not null) req.Headers.TryAddWithoutValidation(SelfEnroll.KeyHeader, key);
        return await client.SendAsync(req);
    }

    private async Task<HttpResponseMessage> EnrollAsync(string? key, string employeeId, string? machineGuid = null)
    {
        using var client = factory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, Enroll)
        {
            Content = JsonContent.Create(new SelfEnrollRequest(
                employeeId, "DESK-SELF", machineGuid ?? Guid.NewGuid().ToString(), "SN-1", "alice", "1.0.0", "Windows 11", "ACME", "Model X"),
                options: ProtocolJson.Options),
        };
        if (key is not null) req.Headers.TryAddWithoutValidation(SelfEnroll.KeyHeader, key);
        return await client.SendAsync(req);
    }

    private async Task<string> SeedEmployeeAsync(HttpClient admin, string code, string name, string? dept = "Ops")
    {
        Assert.Equal(HttpStatusCode.Created, (await admin.PostJsonAsync("/api/v1/employees", new EmployeeUpsert(code, name, dept, null, true))).StatusCode);
        var list = await (await ListAsync(ApiFactory.SiteKey)).ReadAsync<SelfEnrollEmployeeList>();
        return list.Employees.Single(e => e.EmployeeCode == code).EmployeeId;
    }

    [Fact]
    public async Task The_employee_list_requires_the_site_key()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListAsync(null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListAsync("wrong-key")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ListAsync(ApiFactory.SiteKey)).StatusCode);
    }

    [Fact]
    public async Task The_list_shows_only_employees_without_a_device()
    {
        var admin = await factory.AdminAsync();
        var free = $"EMP-FREE-{Guid.NewGuid():N}"[..14];
        var taken = $"EMP-TAKEN-{Guid.NewGuid():N}"[..14];
        await admin.PostJsonAsync("/api/v1/employees", new EmployeeUpsert(free, "Free Person", "Ops", null, true));
        await admin.PostJsonAsync("/api/v1/employees", new EmployeeUpsert(taken, "Taken Person", "Ops", null, true));
        await factory.EnrollDeviceAsync(admin, taken);   // this one now has a device

        var list = await (await ListAsync(ApiFactory.SiteKey)).ReadAsync<SelfEnrollEmployeeList>();

        Assert.Contains(list.Employees, e => e.EmployeeCode == free);
        Assert.DoesNotContain(list.Employees, e => e.EmployeeCode == taken);
    }

    [Fact]
    public async Task Self_enroll_binds_the_device_to_the_chosen_employee_and_drops_them_from_the_list()
    {
        var admin = await factory.AdminAsync();
        var code = $"EMP-SELF-{Guid.NewGuid():N}"[..14];
        var id = await SeedEmployeeAsync(admin, code, "Self Person");

        var enrolled = await (await EnrollAsync(ApiFactory.SiteKey, id)).ReadAsync<EnrollResponse>();
        Assert.False(string.IsNullOrWhiteSpace(enrolled.DeviceId));
        Assert.False(string.IsNullOrWhiteSpace(enrolled.DeviceSecret));
        Assert.Equal(code, enrolled.EmployeeId);

        var list = await (await ListAsync(ApiFactory.SiteKey)).ReadAsync<SelfEnrollEmployeeList>();
        Assert.DoesNotContain(list.Employees, e => e.EmployeeCode == code);
    }

    [Fact]
    public async Task Self_enroll_is_refused_without_a_valid_key_or_for_an_unknown_employee()
    {
        var admin = await factory.AdminAsync();
        var code = $"EMP-BAD-{Guid.NewGuid():N}"[..14];
        var id = await SeedEmployeeAsync(admin, code, "Bad Person");

        Assert.Equal(HttpStatusCode.Unauthorized, (await EnrollAsync(null, id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await EnrollAsync(ApiFactory.SiteKey, Guid.NewGuid().ToString())).StatusCode);
    }

    [Fact]
    public async Task Self_enroll_refuses_a_second_device_for_an_already_enrolled_employee()
    {
        var admin = await factory.AdminAsync();
        var code = $"EMP-DUP-{Guid.NewGuid():N}"[..14];
        var id = await SeedEmployeeAsync(admin, code, "Dup Person");

        // First, enroll a device for them via a token (now they "have" one).
        await factory.EnrollDeviceAsync(admin, code);

        // A self-enroll on a different machine must be refused rather than silently creating a duplicate.
        Assert.Equal(HttpStatusCode.Conflict, (await EnrollAsync(ApiFactory.SiteKey, id, Guid.NewGuid().ToString())).StatusCode);
    }
}
