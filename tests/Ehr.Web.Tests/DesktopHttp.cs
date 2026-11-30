using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ehr.Web.Api.Desktop;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;
using static Ehr.Web.Tests.Browser;

namespace Ehr.Web.Tests;

// The desktop app's requests, as the Desktop*Tests classes make them: its session token as a bearer (none for an
// anonymous request), a body as JSON, and what the answers hold. Each assertion says what was answered when it fails.
internal static class DesktopHttp
{
    public static async Task<HttpResponseMessage> SendAsync(
        WebApplicationFactory<Program> app, HttpMethod method, string path, string? token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null ? null : JsonContent.Create(body, body.GetType(), options: JsonSerializerOptions.Web),
        };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await CreateClient(app).SendAsync(request, Cancel);
    }

    public static Task<HttpResponseMessage> GetAsync(WebApplicationFactory<Program> app, string path, string? token) =>
        SendAsync(app, HttpMethod.Get, path, token);

    public static Task<HttpResponseMessage> PostAsync(WebApplicationFactory<Program> app, string path, string? token, object? body = null) =>
        SendAsync(app, HttpMethod.Post, path, token, body);

    // A GET's answer, which must be a 200.
    public static async Task<T> ReadAsync<T>(WebApplicationFactory<Program> app, string path, string token)
    {
        using var response = await SendAsync(app, HttpMethod.Get, path, token);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Cancel)}");
        return (await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, Cancel))!;
    }

    // The answer, which must be a 200; the response is disposed of.
    public static async Task<T> AnswerAsync<T>(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            return (await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web, Cancel))!;
        }
    }

    // A refusal's words.
    public static async Task<string> ProblemAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<Refusal>(JsonSerializerOptions.Web, Cancel))!.Problem;

    // A refusal with this status and these words; the response is disposed of.
    public static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string problem)
    {
        using (response)
        {
            Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            Assert.Equal(problem, await ProblemAsync(response));
        }
    }

    // A refusal with this status, these words and this code (none, for null).
    public static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string problem, string? code)
    {
        var refusal = await RefusalAsync(response, status);
        Assert.Equal((problem, code), (refusal.Problem, refusal.Code));
    }

    // The refusal, which must have this status.
    public static async Task<Refusal> RefusalAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync(Cancel);
        Assert.True(response.StatusCode == status, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<Refusal>(body, JsonSerializerOptions.Web)!;
    }

    // A 400's problems, field by field; the response is disposed of.
    public static async Task<Dictionary<string, string[]>> ProblemsAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            return (await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors")
                .EnumerateObject().ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(e => e.GetString()!).ToArray());
        }
    }

    // A 400's problems with one field, which it must have.
    public static async Task<List<string>> ErrorsAsync(HttpResponseMessage response, string field)
    {
        var body = await response.Content.ReadAsStringAsync(Cancel);
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode}: {body}");
        var errors = JsonDocument.Parse(body).RootElement.GetProperty("errors");
        Assert.True(errors.TryGetProperty(field, out var messages), body);
        return [.. messages.EnumerateArray().Select(e => e.GetString()!)];
    }

    // A 400 whose one problem with the field is this; the response is disposed of.
    public static async Task AssertFieldAsync(HttpResponseMessage response, string field, string problem)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Cancel)}");
            var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(JsonSerializerOptions.Web, Cancel)).GetProperty("errors");
            Assert.Equal([problem], errors.GetProperty(field).EnumerateArray().Select(e => e.GetString()));
        }
    }
}
