using HB.Chat;
using HB.Orchestration.ChatUi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HB.Chat.Tests;

/// <summary>위젯: 서버 쪽 약속 — 코드 블록은 이스케이프된 글로만 오고, 방 규칙에 형식 안내, 페이지 CSP, 목록 미리보기.</summary>
public sealed class WidgetTests
{
    [Fact]
    public void WidgetFence_RendersAsEscapedCodeWithLanguageClass()
    {
        // 화면(chat.embeds.js)은 code.language-widget의 textContent를 iframe srcdoc으로 넘긴다 — 부모 페이지에는 글자로만 들어와야 한다
        var html = SafeMarkdown.ToHtml("보세요\n\n```widget\n<script>alert(1)</script><b>표</b>\n```\n", SafeMarkdown.Default);
        Assert.Contains("<code class=\"language-widget\">", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;&lt;b&gt;표&lt;/b&gt;", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("<code class=\"language-widget\">", SafeMarkdown.ToHtml("~~~widget\n<b>x</b>\n~~~\n", SafeMarkdown.Default));
    }

    [Theory]
    [InlineData(PermissionLevel.Read)]
    [InlineData(PermissionLevel.Read)]
    [InlineData(PermissionLevel.Command)]
    [InlineData(PermissionLevel.Command)]
    public void RoomRules_TellWidgetFormat(PermissionLevel level)
    {
        var rules = RoomRules.For(level);
        Assert.Contains("```widget", rules);
        Assert.Contains("```html", rules);
        Assert.Contains("'실행'을 눌러야", rules); // 스크립트는 눌러야 돈다 (803e5f13eb C3 · abc6cec3a6 C1)
        Assert.Contains("흉내 내지 않는다", rules); // 승인 카드 · 입력칸 흉내 (abc6cec3a6 C2)
    }

    [Fact]
    public void Preview_CollapsesWidgetBlock()
    {
        var text = "그래프입니다\n\n```widget\n<!DOCTYPE html>\n<html><body>막대</body></html>\n```\n\n막대를 누르면 값이 보입니다.";
        Assert.Equal("그래프입니다 [위젯] 막대를 누르면 값이 보입니다.", RoomList.Preview(text));
        Assert.Equal("코드 <b>x</b>", RoomList.Preview("코드\n```html\n<b>x</b>\n```")); // 다른 코드 블록은 그대로
    }

    [Theory]
    [InlineData("앞\n~~~widget\n<b>x</b>\n~~~\n뒤", "앞 [위젯] 뒤")]                // ~~~ 울타리
    [InlineData("앞\n````widget\n```\n<b>x</b>\n````\n뒤", "앞 [위젯] 뒤")]        // 긴 울타리 안의 짧은 울타리
    [InlineData("앞\r\n```widget\r\n<b>x</b>\r\n```\r\n뒤", "앞 [위젯] 뒤")]       // CRLF
    [InlineData("앞\n```widget\n<b>x</b> 끝나지 않음", "앞 [위젯]")]               // 닫히지 않음 (중지된 턴)
    [InlineData("앞\n```widgets\n<b>x</b>\n```", "앞 <b>x</b>")]                  // 다른 언어 이름은 접지 않음 (울타리 줄만 지움)
    [InlineData("앞\n```chart\n{\"type\":\"bar\"}\n```\n뒤", "앞 [차트] 뒤")]       // 차트 시안 (2026-10-29)
    [InlineData("앞\n~~~chart\n{\"type\":\"pie\"}\n~~~\n뒤", "앞 [차트] 뒤")]
    [InlineData("앞\n```chart\n{\"type\":\"bar\" 끝나지 않음", "앞 [차트]")]
    [InlineData("앞\n```charts\n{}\n```", "앞 {}")]                                 // 다른 언어 이름은 접지 않음
    [InlineData("앞\n```slides\n{\"slides\":[]}\n```\n뒤", "앞 [슬라이드] 뒤")]    // 슬라이드 시안 (2026-10-29)
    [InlineData("앞\n~~~slides\n{}\n~~~\n뒤", "앞 [슬라이드] 뒤")]
    [InlineData("앞\n```mermaid\nmindmap\n  root\n```\n뒤", "앞 [도표] 뒤")]          // Mermaid 도표 (2026-11-07)
    [InlineData("앞\n~~~mermaid\nflowchart LR\n~~~\n뒤", "앞 [도표] 뒤")]
    [InlineData("앞\n```mermaid\nmindmap 끝나지 않음", "앞 [도표]")]
    [InlineData("앞\n```mermaids\nx\n```", "앞 x")]                                // 다른 언어 이름은 접지 않음
    public void Preview_WidgetBlockShapesMatchRenderer(string text, string preview) =>
        Assert.Equal(preview, RoomList.Preview(text)); // (803e5f13eb C6)

    [Fact]
    public void ChartFence_RendersAsEscapedCodeWithLanguageClass()
    {
        // 화면(chat.embeds.js)은 code.language-chart의 textContent를 JSON으로 읽는다 — 부모 페이지에는 글자로만 들어와야 한다
        var html = SafeMarkdown.ToHtml("```chart\n{\"type\":\"bar\",\"data\":{\"labels\":[\"</script><b>\"]}}\n```\n", SafeMarkdown.Default);
        Assert.Contains("<code class=\"language-chart\">", html);
        Assert.Contains("&lt;/script&gt;&lt;b&gt;", html);
        Assert.DoesNotContain("</script>", html);
    }

    [Fact]
    public void RoomRules_TellChartFormat()
    {
        var rules = RoomRules.For(PermissionLevel.Read);
        Assert.Contains("```chart", rules);
        Assert.Contains("Chart.js 설정 JSON", rules);
        Assert.Contains("```slides", rules); // 슬라이드 시안
        Assert.Contains("\"slides\"", rules);
    }

    [Fact]
    public void SlidesFence_RendersAsEscapedCodeWithLanguageClass()
    {
        var html = SafeMarkdown.ToHtml("```slides\n{\"slides\":[{\"body\":\"</script><img src=x>\"}]}\n```\n", SafeMarkdown.Default);
        Assert.Contains("<code class=\"language-slides\">", html);
        Assert.Contains("&lt;/script&gt;&lt;img src=x&gt;", html);
        Assert.DoesNotContain("<img", html);
    }

    [Fact]
    public void MermaidFence_RendersAsEscapedDiagramDiv()
    {
        // Markdig diagrams 확장은 ```mermaid를 code 없는 pre.mermaid로 낸다(< · &만 이스케이프). 화면(chat.embeds.js)은 그 textContent를 그리기 틀로 보낸다
        // — 부모 페이지에는 글자로만 들어와야 한다
        var html = SafeMarkdown.ToHtml("```mermaid\nflowchart LR\n  A[\"</script><img src=x>\"] --> B\n```\n", SafeMarkdown.Default);
        Assert.Contains("<pre class=\"mermaid\">", html);
        Assert.Contains("&lt;/script>&lt;img src=x>", html);
        Assert.DoesNotContain("<img", html);
    }

    [Fact]
    public void RoomRules_TellMermaidFormat() => Assert.Contains("```mermaid", RoomRules.For(PermissionLevel.Read));

    // 앱이 내주는 라이브러리 (npm 배포 파일 그대로, 슬라이드-시안) — 바뀌면 SHA를 같이 갱신
    [Theory]
    [InlineData("chart.umd.min.js", "87364cc2b2a76a6684929e7d6b80b18a897794db38400caff1fcf1791c6925d2", "chart.js.LICENSE.md", "MIT License")]
    [InlineData("reveal.js", "aa1bbbf2617b23a623b23612cb3c5bdb63de512e652bf20fcfa832b045d37844", "reveal.js.LICENSE", "Permission is hereby granted")]
    [InlineData("reveal.css", "615ee850cbbb98a0f688b60ed37b21819a3f54c9f3e6f20e33e63693ab74a0c0", "reveal.js.LICENSE", "Permission is hereby granted")]
    [InlineData("marked.umd.js", "9eb730d2362ae1a8c6201698f17009e16671be6946d3d06503ddc0575283db7c", "marked.LICENSE", "Permission is hereby granted")]
    [InlineData("purify.min.js", "cd37898f9782adf54820c413191b5691803f0f137c799d6edcfd38523b4c2c31", "dompurify.LICENSE", "Apache License")]
    [InlineData("mermaid.min.js", "336df803d87a38b70a01e736e666c8f7601d2ce42f5e47c8fafe5d721074b9a3", "mermaid.LICENSE", "The MIT License")]
    public void Library_IsBundledWithLicense(string file, string sha256, string license, string licenseText)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "HB.Chat", "wwwroot", "lib"));
        Assert.Equal(sha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(root, file)))));
        Assert.Contains(licenseText, File.ReadAllText(Path.Combine(root, license)));
    }

    [Fact]
    public async Task UseWidgetCsp_SetsFrameRulesOnResponses()
    {
        // 상수만이 아니라 미들웨어가 응답에 다는지 (803e5f13eb C7 · abc6cec3a6 C4). Program.cs 연결은 실제 확인(curl 헤더)으로.
        var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());
        app.UseWidgetCsp();
        app.Run(ctx => ctx.Response.WriteAsync("ok"));
        var ctx = new DefaultHttpContext();
        await app.Build()(ctx);
        Assert.Equal("frame-src 'none'; frame-ancestors 'none'", ctx.Response.Headers.ContentSecurityPolicy.ToString());
    }
}
