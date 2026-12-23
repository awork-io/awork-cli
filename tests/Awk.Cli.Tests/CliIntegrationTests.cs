using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Awk.Cli.Tests;

public sealed class CliIntegrationTests
{
    [Fact]
    public async Task DoctorCommand_ShowsWorkspaceAndUser()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, """
                {
                    "firstName": "Test",
                    "lastName": "User",
                    "userContactInfos": [{"type": "email", "value": "test@example.com"}],
                    "workspace": {"name": "Test Workspace"}
                }
                """);
        });

        var result = await RunCliAsync(server.BaseUri, "doctor");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Logged in as", result.StdOut);
        Assert.Contains("Test User", result.StdOut);
        Assert.Contains("test@example.com", result.StdOut);
        Assert.Contains("Test Workspace", result.StdOut);

        var request = server.Requests.Single();
        Assert.Equal("GET", request.Method);
        Assert.Equal("/me", request.Path);
        Assert.Equal("Bearer test-token", request.Headers["Authorization"]);
    }

    [Fact]
    public async Task DoctorCommand_InvalidToken_ShowsError()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 401;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, """{"error": "Unauthorized"}""");
        });

        var result = await RunCliAsync(server.BaseUri, "doctor");
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Authentication failed", result.StdOut);
        Assert.Contains("auth login", result.StdOut);
    }

    [Fact]
    public async Task SearchCommand_SendsExpectedQueryParameters()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"ok\":true}");
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "search",
            "get-search",
            "--search-term",
            "agent",
            "--search-types",
            "user",
            "--top",
            "3",
            "--include-closed-and-stuck",
            "true");

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        Assert.Equal("/search", request.Path);
        Assert.Equal("agent", request.Query["searchTerm"]);
        Assert.Equal("user", request.Query["searchTypes"]);
        Assert.Equal("3", request.Query["top"]);
        Assert.Equal("true", request.Query["includeClosedAndStuck"]);
    }

    [Fact]
    public async Task SelectQueryParam_IsNotSent()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"ok\":true}");
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "users",
            "list",
            "--select",
            "id,firstName");

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        Assert.False(request.Query.ContainsKey("select"));
    }

    [Fact]
    public async Task SelectQueryParam_FiltersResponseFields()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, """
                [
                  {
                    "id": "u1",
                    "firstName": "Ada",
                    "lastName": "Lovelace",
                    "createdOn": "2026-02-01T09:51:40Z"
                  }
                ]
                """);
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "users",
            "list",
            "--select",
            "firstName");

        Assert.Equal(0, result.ExitCode);
        var output = JsonDocument.Parse(result.StdOut);
        var response = output.RootElement.GetProperty("response");
        var item = response.EnumerateArray().Single();
        Assert.Equal("Ada", item.GetProperty("firstName").GetString());
        Assert.Single(item.EnumerateObject()); // Only firstName, not createdOn
    }

    [Fact]
    public async Task RateLimit_RetriesWithRetryAfter()
    {
        var attempts = 0;
        using var server = new TestServer(async ctx =>
        {
            var current = Interlocked.Increment(ref attempts);
            if (current == 1)
            {
                ctx.Response.StatusCode = 429;
                ctx.Response.AddHeader("Retry-After", "0");
                await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"error\":\"rate_limit\"}");
                return;
            }

            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"ok\":true}");
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "users",
            "list");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task UsersAssign_BuildsBodyFromOptions()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 204;
            await ctx.Response.OutputStream.FlushAsync();
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "workspace",
            "absence-regions",
            "users-assign",
            "--set",
            "regionId=region-1",
            "--set-json",
            "userIds=[\"user-1\",\"user-2\"]");

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        Assert.Equal("POST", request.Method);
        Assert.Equal("/absenceregions/users/assign", request.Path);

        var body = JsonDocument.Parse(request.Body ?? "{}");
        Assert.Equal("region-1", body.RootElement.GetProperty("regionId").GetString());
        var ids = body.RootElement.GetProperty("userIds").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal(new[] { "user-1", "user-2" }, ids);
    }

    [Fact]
    public async Task UsersAssign_AcceptsExplicitJsonBody()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 204;
            await ctx.Response.OutputStream.FlushAsync();
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "workspace",
            "absence-regions",
            "users-assign",
            "--body",
            "{\"regionId\":\"region-1\",\"userIds\":[\"user-1\",\"user-2\"]}");

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        Assert.Equal("POST", request.Method);
        Assert.Equal("/absenceregions/users/assign", request.Path);

        var body = JsonDocument.Parse(request.Body ?? "{}");
        Assert.Equal("region-1", body.RootElement.GetProperty("regionId").GetString());
        var ids = body.RootElement.GetProperty("userIds").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal(new[] { "user-1", "user-2" }, ids);
    }

    [Fact]
    public async Task UsersUpdate_PartialOption_MergesWithFetchedUser()
    {
        using var server = new TestServer(async ctx =>
        {
            var path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
            if (ctx.Request.HttpMethod == "GET" && path == "/users/user-1")
            {
                ctx.Response.StatusCode = 200;
                await HttpListenerExtensions.RespondJsonAsync(ctx.Response, """
                    {
                      "firstName": "Old",
                      "lastName": "Name",
                      "birthDate": "1988-01-15",
                      "gender": "other",
                      "title": "Dr",
                      "position": "Engineer",
                      "language": "de"
                    }
                    """);
                return;
            }

            if (ctx.Request.HttpMethod == "PUT" && path == "/users/user-1")
            {
                ctx.Response.StatusCode = 200;
                await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"ok\":true}");
                return;
            }

            ctx.Response.StatusCode = 404;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"error\":\"not found\"}");
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "users",
            "update",
            "user-1",
            "--first-name",
            "New");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, server.Requests.Count);

        var getRequest = server.Requests[0];
        var putRequest = server.Requests[1];
        Assert.Equal("GET", getRequest.Method);
        Assert.Equal("/users/user-1", getRequest.Path);
        Assert.Equal("PUT", putRequest.Method);
        Assert.Equal("/users/user-1", putRequest.Path);

        var body = JsonDocument.Parse(putRequest.Body ?? "{}");
        Assert.Equal("New", body.RootElement.GetProperty("firstName").GetString());
        Assert.Equal("Name", body.RootElement.GetProperty("lastName").GetString());
        Assert.Equal("1988-01-15", body.RootElement.GetProperty("birthDate").GetString());
        Assert.Equal("other", body.RootElement.GetProperty("gender").GetString());
        Assert.Equal("Dr", body.RootElement.GetProperty("title").GetString());
        Assert.Equal("Engineer", body.RootElement.GetProperty("position").GetString());
        Assert.Equal("de", body.RootElement.GetProperty("language").GetString());
    }

    [Fact]
    public async Task PutWithoutMergeRoute_RejectsShorthandBodyOptions()
    {
        var result = await RunCliAsync(
            new Uri("http://127.0.0.1:1/"),
            "auth",
            "accounts",
            "update",
            "account-1",
            "--first-name",
            "New");

        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(0, output.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Contains(
            "requires explicit JSON via --body",
            output.RootElement.GetProperty("response").GetProperty("error").GetString());
    }

    [Fact]
    public async Task UpdateTags_AllowsNestedObjectWithSet()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"ok\":true}");
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "tasks",
            "tags",
            "tasks-update-tags",
            "--set",
            "newTag.name=Priority");

        Assert.Equal(0, result.ExitCode);

        var request = server.Requests.Single();
        Assert.Equal("POST", request.Method);
        Assert.Equal("/tasks/updatetags", request.Path);

        var body = JsonDocument.Parse(request.Body ?? "{}");
        Assert.Equal("Priority", body.RootElement.GetProperty("newTag").GetProperty("name").GetString());
    }

    [Fact]
    public async Task TasksCreate_BuildsBodyFromOptions()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"ok\":true}");
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "tasks",
            "create",
            "--name",
            "Test Task",
            "--base-type",
            "private",
            "--entity-id",
            "user-1",
            "--lists",
            "list-1",
            "--lists",
            "list-2");

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        Assert.Equal("POST", request.Method);
        Assert.Equal("/tasks", request.Path);

        var body = JsonDocument.Parse(request.Body ?? "{}");
        Assert.Equal("Test Task", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("private", body.RootElement.GetProperty("baseType").GetString());
        Assert.Equal("user-1", body.RootElement.GetProperty("entityId").GetString());
        var lists = body.RootElement.GetProperty("lists").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal(new[] { "list-1", "list-2" }, lists);
    }

    [Fact]
    public async Task BodyInlineJson_WritesBody()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"ok\":true}");
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "tasks",
            "create",
            "--body",
            "{\"name\":\"Inline\",\"baseType\":\"private\",\"entityId\":\"user-1\"}");

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        var body = JsonDocument.Parse(request.Body ?? "{}");
        Assert.Equal("Inline", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("private", body.RootElement.GetProperty("baseType").GetString());
        Assert.Equal("user-1", body.RootElement.GetProperty("entityId").GetString());
    }

    [Fact]
    public async Task BodyFile_MergesWithSetOverrides()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"ok\":true}");
        });

        var tempFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFile, "{\"name\":\"FromFile\",\"baseType\":\"private\",\"entityId\":\"user-1\"}");

        var result = await RunCliAsync(
            server.BaseUri,
            "tasks",
            "create",
            "--body",
            "@" + tempFile,
            "--set",
            "name=Override");

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        var body = JsonDocument.Parse(request.Body ?? "{}");
        Assert.Equal("Override", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("private", body.RootElement.GetProperty("baseType").GetString());
    }

    [Fact]
    public async Task SetJson_FileArray_BuildsBodyFromFile()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 204;
            await ctx.Response.OutputStream.FlushAsync();
        });

        var tempFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFile, "[\"u1\",\"u2\"]");

        var result = await RunCliAsync(
            server.BaseUri,
            "workspace",
            "absence-regions",
            "users-assign",
            "--set",
            "regionId=region-1",
            "--set-json",
            "userIds=@" + tempFile);

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        Assert.Equal("POST", request.Method);
        Assert.Equal("/absenceregions/users/assign", request.Path);

        var body = JsonDocument.Parse(request.Body ?? "{}");
        Assert.Equal("region-1", body.RootElement.GetProperty("regionId").GetString());
        var ids = body.RootElement.GetProperty("userIds").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal(new[] { "u1", "u2" }, ids);
    }

    [Fact]
    public async Task InvalidBodyField_ReturnsErrorEnvelope()
    {
        var result = await RunCliAsync(
            new Uri("http://127.0.0.1:1/"),
            "tasks",
            "create",
            "--set",
            "unknown=1");

        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(0, output.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Contains("Unknown body field", output.RootElement.GetProperty("response").GetProperty("error").GetString());
    }

    [Fact]
    public async Task MissingBody_ReturnsErrorEnvelope()
    {
        var result = await RunCliAsync(
            new Uri("http://127.0.0.1:1/"),
            "tasks",
            "create");

        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(0, output.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Contains("Body is required", output.RootElement.GetProperty("response").GetProperty("error").GetString());
    }

    [Fact]
    public async Task Http400_ReturnsEnvelope()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 400;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"error\":\"bad\"}");
        });

        var result = await RunCliAsync(server.BaseUri, "users", "me");
        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(400, output.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Equal("bad", output.RootElement.GetProperty("response").GetProperty("error").GetString());
    }

    [Fact]
    public async Task Http500_ReturnsEnvelopeWithRawBody()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 500;
            var bytes = Encoding.UTF8.GetBytes("boom");
            ctx.Response.ContentType = "text/plain";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        });

        var result = await RunCliAsync(server.BaseUri, "users", "me");
        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(500, output.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Equal("boom", output.RootElement.GetProperty("response").GetString());
    }

    [Fact]
    public async Task NetworkFailure_ReturnsErrorEnvelope()
    {
        var result = await RunCliAsync(new Uri("http://127.0.0.1:1/"), "users", "me");
        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(0, output.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Equal("HttpRequestException", output.RootElement.GetProperty("response").GetProperty("type").GetString());
    }

    [Fact]
    public async Task MissingToken_DoctorShowsLoginHint()
    {
        var envFile = Path.GetTempFileName();
        var configFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(configFile, string.Empty);

        var result = await RunCliAsyncWithoutToken(
            new Uri("http://127.0.0.1:1/"),
            "doctor",
            "--env",
            envFile,
            "--config",
            configFile);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Not logged in", result.StdOut);
        Assert.Contains("auth login", result.StdOut);
    }

    [Fact]
    public async Task MissingToken_ReturnsErrorEnvelope()
    {
        var envFile = Path.GetTempFileName();
        var configFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(configFile, string.Empty);

        var result = await RunCliAsyncWithoutToken(
            new Uri("http://127.0.0.1:1/"),
            "users",
            "me",
            "--env",
            envFile,
            "--config",
            configFile);

        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(0, output.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Contains("No auth token", output.RootElement.GetProperty("response").GetProperty("error").GetString());
    }

    [Fact]
    public async Task TraceId_UsesFallbackHeader()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers["traceparent"] = "00-test";
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"ok\":true}");
        });

        var result = await RunCliAsync(server.BaseUri, "users", "me");
        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal("00-test", output.RootElement.GetProperty("traceId").GetString());
    }

    [Fact]
    public async Task NonJsonResponse_ReturnsRawString()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            var bytes = Encoding.UTF8.GetBytes("plain");
            ctx.Response.ContentType = "text/plain";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        });

        var result = await RunCliAsync(server.BaseUri, "users", "me");
        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal("plain", output.RootElement.GetProperty("response").GetString());
    }

    [Fact]
    public async Task PathParameters_AreOrdered()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"ok\":true}");
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "users",
            "get-contact-info",
            "user-1",
            "contact-1");

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        Assert.Equal("/users/user-1/contactinfo/contact-1", request.Path);
    }

    [Fact]
    public async Task DeleteCommand_UsesDeleteMethod()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 204;
            await ctx.Response.OutputStream.FlushAsync();
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "users",
            "delete",
            "user-1");

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        Assert.Equal("DELETE", request.Method);
        Assert.Equal("/users/user-1", request.Path);
    }

    [Fact]
    public async Task PaginationParams_SendsPageAndPageSize()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "[]");
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "projects",
            "list",
            "--page",
            "2",
            "--page-size",
            "5");

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        Assert.Equal("2", request.Query["page"]);
        Assert.Equal("5", request.Query["pageSize"]);
    }

    [Fact]
    public async Task TasksGet_ResolvesTaskIdentifier()
    {
        const string taskId = "550e8400-e29b-41d4-a716-446655440001";
        using var server = new TestServer(async ctx =>
        {
            var path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
            if (path == "/tasks/key/BUG-1")
            {
                ctx.Response.StatusCode = 200;
                await HttpListenerExtensions.RespondJsonAsync(ctx.Response, $$"""
                    {"id": "{{taskId}}", "taskIdentifier": "BUG-1", "name": "Bug task"}
                    """);
                return;
            }

            ctx.Response.StatusCode = 404;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"error\":\"not found\"}");
        });

        var result = await RunCliAsync(server.BaseUri, "tasks", "get", "BUG-1");

        Assert.Equal(0, result.ExitCode);
        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(taskId, output.RootElement.GetProperty("response").GetProperty("id").GetString());

        var request = server.Requests.Single();
        Assert.Equal("GET", request.Method);
        Assert.Equal("/tasks/key/BUG-1", request.Path);
    }

    [Fact]
    public async Task ProjectsGet_ResolvesProjectKey()
    {
        const string projectId = "550e8400-e29b-41d4-a716-446655440002";
        using var server = new TestServer(async ctx =>
        {
            var path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
            if (path == "/projects/key/BUG")
            {
                ctx.Response.StatusCode = 200;
                await HttpListenerExtensions.RespondJsonAsync(ctx.Response, $$"""
                    {"id": "{{projectId}}", "projectKey": "BUG", "name": "Bug project"}
                    """);
                return;
            }

            ctx.Response.StatusCode = 404;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"error\":\"not found\"}");
        });

        var result = await RunCliAsync(server.BaseUri, "projects", "get", "BUG");

        Assert.Equal(0, result.ExitCode);
        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(projectId, output.RootElement.GetProperty("response").GetProperty("id").GetString());

        var request = server.Requests.Single();
        Assert.Equal("GET", request.Method);
        Assert.Equal("/projects/key/BUG", request.Path);
    }

    [Fact]
    public async Task TasksGet_GuidUsesIdRoute()
    {
        const string taskId = "550e8400-e29b-41d4-a716-446655440003";
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, $$"""
                {"id": "{{taskId}}", "name": "Task by id"}
                """);
        });

        var result = await RunCliAsync(server.BaseUri, "tasks", "get", taskId);

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        Assert.Equal("GET", request.Method);
        Assert.Equal($"/tasks/{taskId}", request.Path);
    }

    [Fact]
    public async Task ProjectsGet_GuidUsesIdRoute()
    {
        const string projectId = "550e8400-e29b-41d4-a716-446655440004";
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, $$"""
                {"id": "{{projectId}}", "name": "Project by id"}
                """);
        });

        var result = await RunCliAsync(server.BaseUri, "projects", "get", projectId);

        Assert.Equal(0, result.ExitCode);
        var request = server.Requests.Single();
        Assert.Equal("GET", request.Method);
        Assert.Equal($"/projects/{projectId}", request.Path);
    }

    [Fact]
    public async Task OutputTable_RendersTableForArrayResponse()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, """
                [
                  {"id": "1", "name": "Alice"},
                  {"id": "2", "name": "Bob"}
                ]
                """);
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "users",
            "list",
            "--output",
            "table");

        Assert.Equal(0, result.ExitCode);
        // Table headers
        Assert.Contains("id", result.StdOut);
        Assert.Contains("name", result.StdOut);
        // Table data
        Assert.Contains("Alice", result.StdOut);
        Assert.Contains("Bob", result.StdOut);
        // Row count footer
        Assert.Contains("2 row(s)", result.StdOut);
        // Table borders (rounded style)
        Assert.Contains("╭", result.StdOut);
        Assert.Contains("╰", result.StdOut);
        // NOT JSON envelope
        Assert.DoesNotContain("statusCode", result.StdOut);
        Assert.DoesNotContain("traceId", result.StdOut);
    }

    [Fact]
    public async Task OutputTable_WithSelect_FiltersColumnsAndRendersTable()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, """
                [
                  {"id": "1", "firstName": "Alice", "lastName": "Smith", "email": "alice@test.com"},
                  {"id": "2", "firstName": "Bob", "lastName": "Jones", "email": "bob@test.com"}
                ]
                """);
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "users",
            "list",
            "--output",
            "table",
            "--select",
            "firstName,lastName");

        Assert.Equal(0, result.ExitCode);
        // Selected columns present
        Assert.Contains("firstName", result.StdOut);
        Assert.Contains("lastName", result.StdOut);
        Assert.Contains("Alice", result.StdOut);
        Assert.Contains("Smith", result.StdOut);
        // Non-selected columns filtered out
        Assert.DoesNotContain("email", result.StdOut);
        Assert.DoesNotContain("alice@test.com", result.StdOut);
    }

    [Fact]
    public async Task OutputTable_WithoutSelect_RendersAllColumns()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, """
                [
                  {"id": "1", "name": "Alice", "email": "alice@test.com"},
                  {"id": "2", "name": "Bob", "email": "bob@test.com"}
                ]
                """);
        });

        var result = await RunCliAsync(
            server.BaseUri,
            "users",
            "list",
            "--output",
            "table");

        Assert.Equal(0, result.ExitCode);
        // All columns present
        Assert.Contains("id", result.StdOut);
        Assert.Contains("name", result.StdOut);
        Assert.Contains("email", result.StdOut);
        // Data present
        Assert.Contains("Alice", result.StdOut);
        Assert.Contains("Bob", result.StdOut);
        Assert.Contains("alice@test.com", result.StdOut);
        // Row count
        Assert.Contains("2 row(s)", result.StdOut);
        // Table borders
        Assert.Contains("╭", result.StdOut);
    }

    [Fact]
    public async Task SkillCommand_OutputsMarkdownGuide()
    {
        var result = await RunCliAsyncWithoutToken(new Uri("http://127.0.0.1:1/"), "skill", "show");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("# awork CLI Guide", result.StdOut);
        Assert.Contains("## Output Contract", result.StdOut);
        Assert.Contains("statusCode", result.StdOut);
        Assert.Contains("jq", result.StdOut);
        Assert.Contains("--select", result.StdOut);
        Assert.Contains("--page-size", result.StdOut);
    }

    [Fact]
    public async Task VersionOption_UsesConfiguredApplicationVersion()
    {
        var result = await RunCliAsyncWithoutToken(new Uri("http://127.0.0.1:1/"), "--version");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"awork {VersionInfo.Version}", result.StdOut.Trim());
    }

    [Fact]
    public async Task VersionShortOption_UsesConfiguredApplicationVersion()
    {
        var result = await RunCliAsyncWithoutToken(new Uri("http://127.0.0.1:1/"), "-v");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"awork {VersionInfo.Version}", result.StdOut.Trim());
    }

    [Fact]
    public async Task Help_IncludesVersionOption()
    {
        var result = await RunCliAsyncWithoutToken(new Uri("http://127.0.0.1:1/"), "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("-v, --version", result.StdOut);
        Assert.Contains("Prints version information", result.StdOut);
    }

    [Fact]
    public async Task JsonEnvelope_SupportsJqStyleExtraction()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.Headers["traceparent"] = "00-abc123";
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, """
                [
                  {"id": "user-1", "firstName": "Alice"},
                  {"id": "user-2", "firstName": "Bob"}
                ]
                """);
        });

        var result = await RunCliAsync(server.BaseUri, "users", "list");

        Assert.Equal(0, result.ExitCode);
        var output = JsonDocument.Parse(result.StdOut);

        // jq '.statusCode'
        Assert.Equal(200, output.RootElement.GetProperty("statusCode").GetInt32());

        // jq '.traceId'
        Assert.Equal("00-abc123", output.RootElement.GetProperty("traceId").GetString());

        // jq '.response[0].id'
        var response = output.RootElement.GetProperty("response");
        Assert.Equal("user-1", response[0].GetProperty("id").GetString());

        // jq '.response[1].firstName'
        Assert.Equal("Bob", response[1].GetProperty("firstName").GetString());

        // jq '.response | length'
        Assert.Equal(2, response.GetArrayLength());
    }

    [Theory]
    [InlineData("project", "NIKE", "/projects/NIKE")]
    [InlineData("task", "NIKE-42", "/tasks/NIKE-42")]
    [InlineData("company", "company-1", "/companies/company-1")]
    [InlineData("user", "user-1", "/users/user-1")]
    [InlineData("document", "doc-1", "/docs/doc-1")]
    [InlineData("time-report", "report-1", "/time-tracking/reports/report-1")]
    [InlineData("task-view", "view-1", "/tasks/views/view-1")]
    public async Task LinksGet_BuildsCanonicalAppEntityLinks(string type, string id, string expectedPath)
    {
        var result = await RunCliAsyncWithoutToken(new Uri("http://127.0.0.1:1/"), "links", "get", type, id);

        Assert.Equal(0, result.ExitCode);
        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(200, output.RootElement.GetProperty("statusCode").GetInt32());
        var response = output.RootElement.GetProperty("response");
        Assert.Equal(expectedPath, response.GetProperty("path").GetString());
        Assert.Equal("https://app.awork.com" + expectedPath, response.GetProperty("url").GetString());
        Assert.Equal("https://app.awork.com", response.GetProperty("baseUrl").GetString());
    }

    [Theory]
    [InlineData("dashboard", "/my/dashboard")]
    [InlineData("account-settings", "/my/profile/mysettings")]
    [InlineData("planner", "/planner/timeline/users")]
    [InlineData("whats-new", "/whats-new")]
    public async Task LinksGet_BuildsStaticAppLinks(string type, string expectedPath)
    {
        var result = await RunCliAsyncWithoutToken(new Uri("http://127.0.0.1:1/"), "links", "get", type);

        Assert.Equal(0, result.ExitCode);
        var output = JsonDocument.Parse(result.StdOut);
        var response = output.RootElement.GetProperty("response");
        Assert.Equal(expectedPath, response.GetProperty("path").GetString());
        Assert.Equal("https://app.awork.com" + expectedPath, response.GetProperty("url").GetString());
    }

    [Fact]
    public async Task LinksGet_BuildsTaskCommentLink()
    {
        var result = await RunCliAsyncWithoutToken(
            new Uri("http://127.0.0.1:1/"),
            "links",
            "get",
            "comment",
            "comment-1",
            "--task",
            "NIKE-42");

        Assert.Equal(0, result.ExitCode);
        var output = JsonDocument.Parse(result.StdOut);
        var response = output.RootElement.GetProperty("response");
        Assert.Equal("/tasks/NIKE-42?comment=comment-1", response.GetProperty("path").GetString());
        Assert.Equal("https://app.awork.com/tasks/NIKE-42?comment=comment-1", response.GetProperty("url").GetString());
    }

    [Fact]
    public async Task LinksGet_BuildsTaskListLink()
    {
        var result = await RunCliAsyncWithoutToken(
            new Uri("http://127.0.0.1:1/"),
            "links",
            "get",
            "task-list",
            "list-1",
            "--project",
            "NIKE");

        Assert.Equal(0, result.ExitCode);
        var output = JsonDocument.Parse(result.StdOut);
        var response = output.RootElement.GetProperty("response");
        Assert.Equal("/projects/NIKE/tasks/list?list=list-1", response.GetProperty("path").GetString());
        Assert.Equal("https://app.awork.com/projects/NIKE/tasks/list?list=list-1", response.GetProperty("url").GetString());
    }

    [Fact]
    public async Task LinksResolve_TaskKey_DoesNotRequireAuth()
    {
        var result = await RunCliAsyncWithoutToken(new Uri("http://127.0.0.1:1/"), "links", "resolve", "NIKE-42");

        Assert.Equal(0, result.ExitCode);
        var output = JsonDocument.Parse(result.StdOut);
        var response = output.RootElement.GetProperty("response");
        Assert.Equal("task", response.GetProperty("type").GetString());
        Assert.Equal("NIKE-42", response.GetProperty("id").GetString());
        Assert.Equal("NIKE-42", response.GetProperty("key").GetString());
        Assert.Equal("https://app.awork.com/tasks/NIKE-42", response.GetProperty("url").GetString());
    }

    [Fact]
    public async Task LinksResolve_UuidProbesTaskViews()
    {
        const string taskViewId = "550e8400-e29b-41d4-a716-446655440000";
        using var server = new TestServer(async ctx =>
        {
            if (ctx.Request.Url?.AbsolutePath == $"/taskviews/{taskViewId}")
            {
                ctx.Response.StatusCode = 200;
                await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"id\":\"550e8400-e29b-41d4-a716-446655440000\"}");
                return;
            }

            ctx.Response.StatusCode = 404;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"error\":\"not found\"}");
        });

        var result = await RunCliAsync(server.BaseUri, "links", "resolve", taskViewId);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(server.Requests, request => request.Path == $"/taskviews/{taskViewId}");
        var output = JsonDocument.Parse(result.StdOut);
        var response = output.RootElement.GetProperty("response");
        Assert.Equal("task-view", response.GetProperty("type").GetString());
        Assert.Equal(taskViewId, response.GetProperty("id").GetString());
        Assert.Equal($"https://app.awork.com/tasks/views/{taskViewId}", response.GetProperty("url").GetString());
    }

    [Fact]
    public async Task LinksGet_CommentWithoutTask_ReturnsErrorEnvelope()
    {
        var result = await RunCliAsyncWithoutToken(new Uri("http://127.0.0.1:1/"), "links", "get", "comment", "comment-1");

        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(0, output.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Contains(
            "task key or id is required",
            output.RootElement.GetProperty("response").GetProperty("error").GetString());
    }

    [Fact]
    public async Task DocumentFilesCreate_UploadsRawBinaryPngWithFilenameAndMimeType()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"id\":\"file-1\",\"name\":\"shot.png\"}");
        });

        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF, 0xFE, 0x80, 0x01, 0x02, 0x03 };
        var tempDir = Path.Combine(Path.GetTempPath(), $"awork-cli-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var filePath = Path.Combine(tempDir, "shot.png");

        try
        {
            await File.WriteAllBytesAsync(filePath, pngBytes);

            var result = await RunCliAsync(
                server.BaseUri,
                "documents",
                "files",
                "create-files",
                "doc-1",
                "--file",
                filePath);

            Assert.Equal(0, result.ExitCode);
            var request = server.Requests.Single();
            Assert.Equal("POST", request.Method);
            Assert.Equal("/documents/doc-1/files", request.Path);
            Assert.StartsWith("multipart/form-data", request.Headers["Content-Type"], StringComparison.OrdinalIgnoreCase);

            var rawBytes = Assert.IsType<byte[]>(request.RawBodyBytes);
            var headerText = Encoding.Latin1.GetString(rawBytes);
            Assert.Contains("name=file", headerText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("filename=shot.png", headerText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Content-Type: image/png", headerText, StringComparison.OrdinalIgnoreCase);
            Assert.True(ContainsSubsequence(rawBytes, pngBytes), "Expected exact raw PNG bytes in multipart body.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DocumentFilesCreate_WithAtPrefixAndRateLimitRetry_RetriesWithIntactBytes()
    {
        var attempts = 0;
        using var server = new TestServer(async ctx =>
        {
            var current = Interlocked.Increment(ref attempts);
            if (current == 1)
            {
                ctx.Response.StatusCode = 429;
                ctx.Response.AddHeader("Retry-After", "0");
                await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"error\":\"rate_limit\"}");
                return;
            }

            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{\"id\":\"file-2\",\"name\":\"retry.png\"}");
        });

        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0xFF, 0xD8, 0xFF, 0x00, 0xFE, 0x81 };
        var tempDir = Path.Combine(Path.GetTempPath(), $"awork-cli-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var filePath = Path.Combine(tempDir, "retry.png");

        try
        {
            await File.WriteAllBytesAsync(filePath, pngBytes);

            var result = await RunCliAsync(
                server.BaseUri,
                "documents",
                "files",
                "create-files",
                "doc-2",
                "--file",
                "@" + filePath);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(2, server.Requests.Count);
            foreach (var request in server.Requests)
            {
                var rawBytes = Assert.IsType<byte[]>(request.RawBodyBytes);
                Assert.True(ContainsSubsequence(rawBytes, pngBytes), "Expected exact raw bytes on every retry attempt.");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DocumentFilesCreate_MissingFile_ReturnsErrorWithoutRequest()
    {
        using var server = new TestServer(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await HttpListenerExtensions.RespondJsonAsync(ctx.Response, "{}");
        });

        var missingPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.png");
        var result = await RunCliAsync(
            server.BaseUri,
            "documents",
            "files",
            "create-files",
            "doc-3",
            "--file",
            missingPath);

        var output = JsonDocument.Parse(result.StdOut);
        Assert.Equal(0, output.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Contains(
            "Upload file not found",
            output.RootElement.GetProperty("response").GetProperty("error").GetString());
        Assert.Empty(server.Requests);
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match) return true;
        }

        return false;
    }

    private static Task<CliResult> RunCliAsync(Uri baseUri, params string[] args) =>
        RunCliAsyncWithEnv(baseUri, true, null, args);

    private static Task<CliResult> RunCliAsyncWithoutToken(Uri baseUri, params string[] args) =>
        RunCliAsyncWithEnv(baseUri, false, null, args);

    private static async Task<CliResult> RunCliAsyncWithEnv(
        Uri baseUri,
        bool includeToken,
        Dictionary<string, string?>? envOverrides,
        params string[] args)
    {
        var cliDll = FindCliDll();
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        psi.ArgumentList.Add(cliDll);
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        psi.Environment["AWK_TEST_BASE_URL"] = baseUri.ToString().TrimEnd('/');

        if (includeToken)
        {
            psi.Environment["AWORK_TOKEN"] = "test-token";
        }
        else
        {
            psi.Environment.Remove("AWORK_TOKEN");
            psi.Environment.Remove("AWK_TOKEN");
            psi.Environment.Remove("AWORK_BEARER_TOKEN");
            psi.Environment.Remove("BEARER_TOKEN");
        }

        if (envOverrides is not null)
        {
            foreach (var (key, value) in envOverrides)
            {
                if (value is null)
                {
                    psi.Environment.Remove(key);
                }
                else
                {
                    psi.Environment[key] = value;
                }
            }
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CLI process.");
        var stdOutTask = process.StandardOutput.ReadToEndAsync();
        var stdErrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return new CliResult(process.ExitCode, await stdOutTask, await stdErrTask);
    }

    private static string FindCliDll()
    {
        var root = FindRepoRoot();

        // Try RID-specific path first (self-contained build)
        var binDir = Path.Combine(root, "src", "Awk.Cli", "bin", "Debug", "net10.0");
        if (Directory.Exists(binDir))
        {
            var ridDirs = Directory.GetDirectories(binDir);
            foreach (var ridDir in ridDirs)
            {
                var ridPath = Path.Combine(ridDir, "awork.dll");
                if (File.Exists(ridPath)) return ridPath;
            }
        }

        // Fallback to non-RID path
        var path = Path.Combine(binDir, "awork.dll");
        if (File.Exists(path)) return path;

        throw new FileNotFoundException("CLI build output not found. Build the CLI before running tests.", path);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var marker = Path.Combine(dir.FullName, "awork-cli.slnx");
            if (File.Exists(marker))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repo root (awork-cli.slnx).");
    }

    private sealed record CliResult(int ExitCode, string StdOut, string StdErr);
}

internal sealed class TestServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly Func<HttpListenerContext, Task> _handler;
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private readonly TaskCompletionSource<bool> _firstRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TestServer(Func<HttpListenerContext, Task> handler)
    {
        _handler = handler;
        var port = GetFreePort();
        BaseUri = new Uri($"http://127.0.0.1:{port}/");
        _listener = new HttpListener();
        _listener.Prefixes.Add(BaseUri.ToString());
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    internal Uri BaseUri { get; }

    internal IReadOnlyList<RecordedRequest> Requests => _requests.ToList();

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Close();
        try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext? ctx = null;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch
            {
                break;
            }

            if (ctx is null) continue;
            var request = await CaptureRequestAsync(ctx.Request);
            _requests.Enqueue(request);
            _firstRequest.TrySetResult(true);
            await _handler(ctx);
            ctx.Response.OutputStream.Close();
        }
    }

    private static async Task<RecordedRequest> CaptureRequestAsync(HttpListenerRequest request)
    {
        string? body = null;
        byte[]? rawBodyBytes = null;
        if (request.HasEntityBody)
        {
            using var ms = new MemoryStream();
            await request.InputStream.CopyToAsync(ms);
            rawBodyBytes = ms.ToArray();
            body = (request.ContentEncoding ?? Encoding.UTF8).GetString(rawBodyBytes);
        }

        return new RecordedRequest(
            request.HttpMethod,
            request.Url?.AbsolutePath ?? string.Empty,
            request.Url?.Query ?? string.Empty,
            request.Headers,
            body,
            rawBodyBytes);
    }

    private static int GetFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

internal sealed record RecordedRequest(
    string Method,
    string Path,
    string RawQuery,
    System.Collections.Specialized.NameValueCollection Headers,
    string? Body,
    byte[]? RawBodyBytes = null)
{
    internal IReadOnlyDictionary<string, string> Query
    {
        get
        {
            if (string.IsNullOrWhiteSpace(RawQuery)) return new Dictionary<string, string>();
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var query = RawQuery.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            foreach (var pair in query)
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 0) continue;
                var key = WebUtility.UrlDecode(parts[0]);
                var value = parts.Length > 1 ? WebUtility.UrlDecode(parts[1]) : string.Empty;
                dict[key] = value;
            }
            return dict;
        }
    }
}

internal static class HttpListenerExtensions
{
    internal static async Task RespondJsonAsync(HttpListenerResponse response, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        response.ContentType = "application/json";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
    }
}
