using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using HB.Chat;

namespace HB.Chat.Tests;

/// <summary>
/// 화면 노릇으로 시험 앱을 부른다: 읽기는 JSON, 바꾸기는 화면과 같은 머리글(Origin · 위조 방지 토큰)로. 옮겨 가기는 따라가지 않는다.
/// Kestrel 주소로 바로 부른다 — Kestrel 모드의 Factory.CreateClient는 AllowAutoRedirect=false를 듣지 않는다(실측).
/// </summary>
internal sealed class AppClient(ChatApp app) : IDisposable
{
    public HttpClient Http { get; } = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true }) { BaseAddress = app.BaseAddress };

    private string? _token;

    public async Task<T> GetAsync<T>(string url) => (await Http.GetFromJsonAsync<T>(url))!;

    /// <summary>위조 방지 토큰 — 처음 바꿀 때 저절로 받는다. 바꾸기 하나만 재빨리 보내야 하는 시험은 미리 부른다.</summary>
    public async Task<string> TokenAsync() => _token ??= (string)(await GetAsync<JsonNode>("/v2/token"))["token"]!;

    public async Task<HttpResponseMessage> SendAsync(string url, params (string Key, string Value)[] form)
    {
        var token = await TokenAsync();
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent([new("__RequestVerificationToken", token), .. form.Select(f => KeyValuePair.Create(f.Key, f.Value))]),
        };
        req.Headers.Add("Origin", app.BaseAddress.GetLeftPart(UriPartial.Authority));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await Http.SendAsync(req);
    }

    public async Task<(HttpStatusCode Code, string Text)> PostAsync(string url, params (string Key, string Value)[] form)
    {
        using var res = await SendAsync(url, form);
        var text = await res.Content.ReadAsStringAsync();
        // JSON을 받겠다고 한 요청에는 거절한 글이 따옴표로 싼 JSON 문자열로 온다 (화면의 api.ts도 푼다)
        if (!res.IsSuccessStatusCode && res.Content.Headers.ContentType?.MediaType == "application/json") text = JsonSerializer.Deserialize<string>(text)!;
        return (res.StatusCode, text);
    }

    /// <summary>첫 화면 · 설정 처리기의 성공 답. 거절이면 까닭과 함께 실패한다.</summary>
    public async Task<PostedJson> DoneAsync(string url, params (string Key, string Value)[] form)
    {
        using var res = await SendAsync(url, form);
        Assert.True(res.StatusCode == HttpStatusCode.OK, $"{url}: {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
        return (await res.Content.ReadFromJsonAsync<PostedJson>())!;
    }

    public void Dispose() => Http.Dispose();
}
