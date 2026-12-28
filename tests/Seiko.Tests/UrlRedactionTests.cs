using System.Text;
using Xunit;

namespace Seiko.Tests;

public sealed class UrlRedactionTests
{
    [Theory]
    [InlineData("GET http://demo:PASS,SECRET_SENTINEL@127.0.0.1/index.json?token=QUERY_SENTINEL")]
    [InlineData("GET http://demo:PASS;OTHER@127.0.0.1/index.json?token=QUERY_SENTINEL")]
    [InlineData("GET http://demo:PASS@[::1]:8080/index.json?token=QUERY_SENTINEL")]
    [InlineData("GET http://demo:PASS@127.0.0.1/index.json?a=b,c&d=[1;2]")]
    [InlineData("GET (http://demo:PASS@127.0.0.1/index.json?token=QUERY_SENTINEL) done")]
    [InlineData("GET http://demo:PASS@127.0.0.1/index.json?token=QUERY_SENTINEL).")]
    [InlineData("url=https://demo:PASS@example.invalid/a,b.json?x=QUERY, done")]
    [InlineData("bad http://demo:PASS@127.0.0.1:notaport/index.json?t=QUERY end")]
    public void RedactText_RemovesCredentialsFromEveryUrlShape(string text)
    {
        var result = Urls.RedactText(text);

        Assert.DoesNotContain("PASS", result);
        Assert.DoesNotContain("QUERY", result);
        Assert.DoesNotContain("SECRET_SENTINEL", result);
        Assert.DoesNotContain("OTHER", result);
    }

    [Fact]
    public void RedactText_KeepsTextAroundTheUrl()
    {
        var result = Urls.RedactText(
            "source 'x' index http://demo:PASS@example.invalid/a.json?a=1 done"
        );

        Assert.Equal("source 'x' index http://example.invalid/a.json done", result);
    }

    [Fact]
    public void RedactText_KeepsAnEmptyIpv6()
    {
        var result = Urls.RedactText("GET http://[::1]:8080/a.json?t=Q");

        Assert.Equal("GET http://[::1]:8080/a.json", result);
    }

    [Theory]
    [InlineData(
        "error 'https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL' (bad)",
        "error 'https://127.0.0.1/my%20folder/pkg@v1/index.json' (bad)"
    )]
    [InlineData(
        "error https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL done",
        "error https://127.0.0.1/my folder/pkg@v1/index.json done"
    )]
    [InlineData(
        "failed 'https:/user:PASS WORD@127.0.0.1/a?sig=SEC' (bad)",
        "failed 'https:/127.0.0.1/a' (bad)"
    )]
    [InlineData(
        "failed 'https:/user:PASS/PART/WORD@127.0.0.1/a?sig=SEC' (bad)",
        "failed 'https:/127.0.0.1/a' (bad)"
    )]
    [InlineData(
        "failed 'https:/user:PASS/@127.0.0.1/a?sig=SEC' (bad)",
        "failed 'https:/127.0.0.1/a' (bad)"
    )]
    public void RedactText_RedactsEmbeddedSpacePathsAndMalformedCredentials(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
    }

    [Theory]
    [InlineData("http://demo:PASS,SECRET@127.0.0.1/index.json?token=QUERY")]
    [InlineData("http://demo:PASS@[::1]:8080/index.json?token=QUERY")]
    public void TryGetHttp_RedactsTheWholeUri(string url)
    {
        Assert.True(Urls.TryGetHttp(url, out var uri));

        var result = Urls.Redact(uri!);

        Assert.DoesNotContain("PASS", result);
        Assert.DoesNotContain("QUERY", result);
    }

    public static TheoryData<string, string> StructuredAddressRedactions =>
        new()
        {
            {
                "https://127.0.0.1/a?sig=FIRST SECRETTAIL https://127.0.0.1/b",
                "https://127.0.0.1/a"
            },
            { "https://127.0.0.1/a?x=A SECRETTAIL foo:bar@baz", "https://127.0.0.1/a" },
            { "https://127.0.0.1/a?token=FIRST SECRETTAIL", "https://127.0.0.1/a" },
            { "https://127.0.0.1/a?sig=FIRST'SECRET", "https://127.0.0.1/a" },
            { "https://127.0.0.1/p q:a@v/r?key=SECRET", "https://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r" },
            { "https://127.0.0.1/p /q:a@v/r?key=SECRET", "https://127.0.0.1/p%20/*eb6e41176731c9ae@v/r" },
            {
                "https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL",
                "https://127.0.0.1/my%20folder/pkg@v1/index.json"
            },
            { "http://user:PASS WORD@127.0.0.1/a?sig=SEC", "http://127.0.0.1/a" },
            { "user:PASS WORD@127.0.0.1/a?sig=SEC", "127.0.0.1/a" },
            { "//user:PASS WORD@127.0.0.1/a?sig=SEC", "//127.0.0.1/a" },
            { "https:/user:PASS WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a" },
            { "https:/user:PASS/PART/WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a" },
            { "https:/user:PASS/a:b/c@127.0.0.1/q", "https:/127.0.0.1/q" },
            { "https:/user:PASS/a:b/@127.0.0.1/q", "https:/127.0.0.1/q" },
            { "https://127.0.0.1/p@a /q:a@v/r?key=SECRET", "https://127.0.0.1/p@a%20/*eb6e41176731c9ae@v/r" },
            { "https:/user:PASS?extra@127.0.0.1/a", "https:/127.0.0.1/a" },
            { "user:PASS#WORD@127.0.0.1/a", "127.0.0.1/a" },
            { "/prefix/user:PASS/a/b@127.0.0.1/path?sig=SEC", "/prefix/127.0.0.1/path" },
            { "/user:PASS/WORD@127.0.0.1/a", "/127.0.0.1/a" },
            { "C:/user:PASS/a/b@127.0.0.1/path?sig=SEC", "C:/127.0.0.1/path" },
            {
                "https://127.0.0.1/a https://127.0.0.1/b",
                "https://127.0.0.1/a%20https://127.0.0.1/b"
            },
            { "\\\\user:PASS@127.0.0.1\\a?sig=SECRET", "\\\\127.0.0.1\\a" },
            {
                "https://127.0.0.1/a https://user:PASS@127.0.0.1/b",
                "https://127.0.0.1/a%20https://127.0.0.1/b"
            },
            { "https:/ACCESSKEY@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a" },
            { "//ACCESSKEY@127.0.0.1/a", "//127.0.0.1/a" },
            { "https:/user:PASS@WORD@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a" },
            {
                "https://127.0.0.1/pkg/https://EXAMPLE.invalid:443/pkg@v1/a?sig=SEC",
                "https://127.0.0.1/pkg/https://EXAMPLE.invalid:443/pkg@v1/a"
            },
            {
                "https://127.0.0.1/redirect/http://localhost:80",
                "https://127.0.0.1/redirect/http://localhost:80"
            },
            {
                "https://127.0.0.1/redirect/http://localhost/",
                "https://127.0.0.1/redirect/http://localhost/"
            },
            {
                "https://127.0.0.1/pkg http://AbCd:80/a",
                "https://127.0.0.1/pkg%20http://AbCd:80/a"
            },
            {
                "https://127.0.0.1/p  https://EXAMPLE.invalid:443/path",
                "https://127.0.0.1/p%20%20https://EXAMPLE.invalid:443/path"
            },
            {
                "https://127.0.0.1/p%20https://user:PASS@127.0.0.1/b",
                "https://127.0.0.1/p%20https://127.0.0.1/b"
            },
            { "https://127.0.0.1/a failed b/c?sig=SECRET", "https://127.0.0.1/a%20failed%20b/c" },
            { "https:/user:PASS failed WORD@127.0.0.1/x", "https:/127.0.0.1/x" },
            { "https://127.0.0.1/p 123 a?sig=SECRET", "https://127.0.0.1/p%20123%20a" },
        };

    public static TheoryData<string, string> FreeTextRedactions =>
        new()
        {
            {
                "https://127.0.0.1/a?sig=FIRST SECRETTAIL https://127.0.0.1/b",
                "https://127.0.0.1/a https://127.0.0.1/b"
            },
            { "https://127.0.0.1/a?x=A SECRETTAIL foo:bar@baz", "https://127.0.0.1/a" },
            { "https://127.0.0.1/a?token=FIRST SECRETTAIL", "https://127.0.0.1/a" },
            { "https://127.0.0.1/a?sig=FIRST'SECRET", "https://127.0.0.1/a" },
            { "https://127.0.0.1/p q:a@v/r?key=SECRET", "https://127.0.0.1/p q:*ca978112ca1bbdca@v/r" },
            { "https://127.0.0.1/p /q:a@v/r?key=SECRET", "https://127.0.0.1/p /*eb6e41176731c9ae@v/r" },
            {
                "https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL",
                "https://127.0.0.1/my folder/pkg@v1/index.json"
            },
            { "http://user:PASS WORD@127.0.0.1/a?sig=SEC", "http://127.0.0.1/a" },
            { "user:PASS WORD@127.0.0.1/a?sig=SEC", "127.0.0.1/a" },
            { "//user:PASS WORD@127.0.0.1/a?sig=SEC", "//127.0.0.1/a" },
            { "https:/user:PASS WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a" },
            { "https:/user:PASS/PART/WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a" },
            { "https:/user:PASS/a:b/c@127.0.0.1/q", "https:/127.0.0.1/q" },
            { "https:/user:PASS/a:b/@127.0.0.1/q", "https:/127.0.0.1/q" },
            { "https://127.0.0.1/p@a /q:a@v/r?key=SECRET", "https://127.0.0.1/p@a /*eb6e41176731c9ae@v/r" },
            { "https:/user:PASS?extra@127.0.0.1/a", "https:/127.0.0.1/a" },
            { "user:PASS#WORD@127.0.0.1/a", "127.0.0.1/a" },
            { "/prefix/user:PASS/a/b@127.0.0.1/path?sig=SEC", "/prefix/127.0.0.1/path" },
            { "/user:PASS/WORD@127.0.0.1/a", "/127.0.0.1/a" },
            { "C:/user:PASS/a/b@127.0.0.1/path?sig=SEC", "C:/*be0c5a5c56344c7d@127.0.0.1/path" },
            {
                "https://127.0.0.1/a https://127.0.0.1/b",
                "https://127.0.0.1/a https://127.0.0.1/b"
            },
            { "\\\\user:PASS@127.0.0.1\\a?sig=SECRET", "\\\\127.0.0.1\\a" },
            { "u:PASS@127.0.0.1/a", "u:*2f9acb02faa121bb@127.0.0.1/a" },
            {
                "https://127.0.0.1/a https://user:PASS@127.0.0.1/b",
                "https://127.0.0.1/a https://127.0.0.1/b"
            },
            { "https:/ACCESSKEY@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a" },
            { "//ACCESSKEY@127.0.0.1/a", "//127.0.0.1/a" },
            { "https:/user:PASS@WORD@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a" },
            { "U:PASS@127.0.0.1/path", "U:*2f9acb02faa121bb@127.0.0.1/path" },
            {
                "https://127.0.0.1/pkg/https://EXAMPLE.invalid:443/pkg@v1/a?sig=SEC",
                "https://127.0.0.1/pkg/https://EXAMPLE.invalid:443/pkg@v1/a"
            },
            {
                "https://127.0.0.1/redirect/http://localhost:80",
                "https://127.0.0.1/redirect/http://localhost:80"
            },
            {
                "https://127.0.0.1/redirect/http://localhost/",
                "https://127.0.0.1/redirect/http://localhost/"
            },
            { "https://127.0.0.1/pkg http://AbCd:80/a", "https://127.0.0.1/pkg http://abcd/a" },
            {
                "https://127.0.0.1/p  https://EXAMPLE.invalid:443/path",
                "https://127.0.0.1/p  https://example.invalid/path"
            },
            {
                "https://127.0.0.1/p%20https://user:PASS@127.0.0.1/b",
                "https://127.0.0.1/p%20https://127.0.0.1/b"
            },
            { "https://127.0.0.1/a failed b/c?sig=SECRET", "https://127.0.0.1/a failed b/c" },
            { "https:/user:PASS failed WORD@127.0.0.1/x", "https:/127.0.0.1/x" },
            { "https://127.0.0.1/p 123 a?sig=SECRET", "https://127.0.0.1/p 123 a" },
        };

    public static TheoryData<string, string> ValueRedactions =>
        new()
        {
            {
                "https://127.0.0.1/a?sig=FIRST SECRETTAIL https://127.0.0.1/b",
                "https://127.0.0.1/a"
            },
            { "https://127.0.0.1/a?x=A SECRETTAIL foo:bar@baz", "https://127.0.0.1/a" },
            { "https://127.0.0.1/a?token=FIRST SECRETTAIL", "https://127.0.0.1/a" },
            { "https://127.0.0.1/a?sig=FIRST'SECRET", "https://127.0.0.1/a" },
            { "https://127.0.0.1/p q:a@v/r?key=SECRET", "https://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r" },
            { "https://127.0.0.1/p /q:a@v/r?key=SECRET", "https://127.0.0.1/p%20/*eb6e41176731c9ae@v/r" },
            {
                "https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL",
                "https://127.0.0.1/my%20folder/pkg@v1/index.json"
            },
            { "http://user:PASS WORD@127.0.0.1/a?sig=SEC", "http://127.0.0.1/a" },
            { "user:PASS WORD@127.0.0.1/a?sig=SEC", "127.0.0.1/a" },
            { "//user:PASS WORD@127.0.0.1/a?sig=SEC", "//127.0.0.1/a" },
            { "https:/user:PASS WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a" },
            { "https:/user:PASS/PART/WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a" },
            { "https:/user:PASS/a:b/c@127.0.0.1/q", "https:/127.0.0.1/q" },
            { "https:/user:PASS/a:b/@127.0.0.1/q", "https:/127.0.0.1/q" },
            { "https://127.0.0.1/p@a /q:a@v/r?key=SECRET", "https://127.0.0.1/p@a%20/*eb6e41176731c9ae@v/r" },
            { "https:/user:PASS?extra@127.0.0.1/a", "https:/127.0.0.1/a" },
            { "user:PASS#WORD@127.0.0.1/a", "127.0.0.1/a" },
            { "/prefix/user:PASS/a/b@127.0.0.1/path?sig=SEC", "/prefix/127.0.0.1/path" },
            { "/user:PASS/WORD@127.0.0.1/a", "/127.0.0.1/a" },
            { "C:/user:PASS/a/b@127.0.0.1/path?sig=SEC", "C:/127.0.0.1/path" },
            {
                "https://127.0.0.1/a https://127.0.0.1/b",
                "https://127.0.0.1/a%20https://127.0.0.1/b"
            },
            { "\\\\user:PASS@127.0.0.1\\a?sig=SECRET", "\\\\127.0.0.1\\a" },
            { "u:PASS@127.0.0.1/a", "u:*2f9acb02faa121bb@127.0.0.1/a" },
            {
                "https://127.0.0.1/a https://user:PASS@127.0.0.1/b",
                "https://127.0.0.1/a%20https://127.0.0.1/b"
            },
            { "https:/ACCESSKEY@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a" },
            { "//ACCESSKEY@127.0.0.1/a", "//127.0.0.1/a" },
            { "https:/user:PASS@WORD@127.0.0.1/a?sig=SECRET", "https:/127.0.0.1/a" },
            { "U:PASS@127.0.0.1/path", "U:*2f9acb02faa121bb@127.0.0.1/path" },
            {
                "https://127.0.0.1/pkg/https://EXAMPLE.invalid:443/pkg@v1/a?sig=SEC",
                "https://127.0.0.1/pkg/https://EXAMPLE.invalid:443/pkg@v1/a"
            },
            {
                "https://127.0.0.1/redirect/http://localhost:80",
                "https://127.0.0.1/redirect/http://localhost:80"
            },
            {
                "https://127.0.0.1/redirect/http://localhost/",
                "https://127.0.0.1/redirect/http://localhost/"
            },
            {
                "https://127.0.0.1/pkg http://AbCd:80/a",
                "https://127.0.0.1/pkg%20http://AbCd:80/a"
            },
            {
                "https://127.0.0.1/p  https://EXAMPLE.invalid:443/path",
                "https://127.0.0.1/p%20%20https://EXAMPLE.invalid:443/path"
            },
            {
                "https://127.0.0.1/p%20https://user:PASS@127.0.0.1/b",
                "https://127.0.0.1/p%20https://127.0.0.1/b"
            },
            { "https://127.0.0.1/a failed b/c?sig=SECRET", "https://127.0.0.1/a%20failed%20b/c" },
            { "https:/user:PASS failed WORD@127.0.0.1/x", "https:/127.0.0.1/x" },
            { "https://127.0.0.1/p 123 a?sig=SECRET", "https://127.0.0.1/p%20123%20a" },
        };

    [Theory]
    [MemberData(nameof(StructuredAddressRedactions))]
    public void RedactAddress_RedactsStructuredHttpAddress(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactAddress(input));
    }

    [Theory]
    [MemberData(nameof(StructuredAddressRedactions))]
    public void RedactUrlAddress_RedactsStructuredHttpAddress(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactUrlAddress(input));
    }

    [Theory]
    [MemberData(nameof(ValueRedactions))]
    public void RedactValue_RedactsStructuredHttpAddress(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [MemberData(nameof(FreeTextRedactions))]
    public void RedactText_RedactsStructuredHttpAddress(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactText(input));
    }

    [Theory]
    [InlineData("error https://127.0.0.1/a?token=FIRST SECRETTAIL", "error https://127.0.0.1/a")]
    [InlineData(
        "error https://127.0.0.1/a?sig=FIRST SECRETTAIL https://127.0.0.1/b",
        "error https://127.0.0.1/a https://127.0.0.1/b"
    )]
    [InlineData("error 'https://127.0.0.1/a?sig=FIRST'SECRET'", "error 'https://127.0.0.1/a'")]
    [InlineData("failed user:PASS WORD@127.0.0.1/a?sig=SEC", "failed 127.0.0.1/a")]
    [InlineData("failed //user:PASS WORD@127.0.0.1/a?sig=SEC", "failed //127.0.0.1/a")]
    [InlineData("failed 'https:/user:PASS/a:b/c@127.0.0.1/q'", "failed 'https:/127.0.0.1/q'")]
    [InlineData("error https://127.0.0.1/a?sig=FIRST; SECRETTAIL", "error https://127.0.0.1/a;")]
    [InlineData("error https://127.0.0.1/a?sig=FIRST, SECRETTAIL", "error https://127.0.0.1/a,")]
    [InlineData("error 'https://127.0.0.1/a?sig=FIRST' SECRETTAIL'", "error 'https://127.0.0.1/a'")]
    [InlineData("error https://127.0.0.1/a?x=FIRST^SECRETTAIL", "error https://127.0.0.1/a")]
    [InlineData("failed user:PASS WORD THREE@127.0.0.1/a?sig=SEC", "failed 127.0.0.1/a")]
    [InlineData("failed //user:PASS WORD THREE@127.0.0.1/a?sig=SEC", "failed //127.0.0.1/a")]
    [InlineData("Note: @alice", "Note: @alice")]
    [InlineData("error: pkg@v1.2", "error: pkg@v1.2")]
    [InlineData("failed: @team/pkg", "failed: @team/pkg")]
    public void RedactText_RedactsEmbeddedQueryAndCredentialBoundaries(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
    }

    [Theory]
    [InlineData("error user:PASS @127.0.0.1/a", "error 127.0.0.1/a")]
    [InlineData("error https:/user:PASS WORD THREE@127.0.0.1/q", "error https:/127.0.0.1/q")]
    [InlineData("error https://127.0.0.1/a?sig=FIRST; secret123", "error https://127.0.0.1/a;")]
    [InlineData("error https://127.0.0.1/a?token=xx lowercase123", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?token=xx lowercase", "error https://127.0.0.1/a")]
    [InlineData(
        "error https://127.0.0.1/a?token=xx Failed to open",
        "error https://127.0.0.1/a Failed to open"
    )]
    [InlineData("error https://127.0.0.1/a b c/d?sig=SECRET", "error https://127.0.0.1/a b c/d")]
    [InlineData(
        "error 'https://127.0.0.1/a?sig=FIRST' WORD SECRETTAIL'",
        "error 'https://127.0.0.1/a'"
    )]
    [InlineData(
        "error https://127.0.0.1/a https://user:PASS@127.0.0.1/b",
        "error https://127.0.0.1/a https://127.0.0.1/b"
    )]
    [InlineData(
        "error https://127.0.0.1/a?key=1 Failed to open",
        "error https://127.0.0.1/a Failed to open"
    )]
    [InlineData(
        "see https://127.0.0.1/a failed: timeout",
        "see https://127.0.0.1/a failed: timeout"
    )]
    public void RedactText_RedactsDeterministicCredentialAndQueryBoundaries(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
    }

    [Theory]
    [InlineData("error https://127.0.0.1/a?token=xx secret done", "error https://127.0.0.1/a done")]
    [InlineData("error https://127.0.0.1/a?token=xx secret tail", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?token=123 SECRET", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?sig=first moreSecret", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?token=abc 123456", "error https://127.0.0.1/a")]
    [InlineData(
        "error https://127.0.0.1/a?x=abc request timed out",
        "error https://127.0.0.1/a request timed out"
    )]
    [InlineData(
        "error https://127.0.0.1/a?sig=abc connection lost",
        "error https://127.0.0.1/a connection lost"
    )]
    [InlineData("error https://127.0.0.1/a missing file", "error https://127.0.0.1/a missing file")]
    [InlineData(
        "error https://127.0.0.1/a failed https://user:PASS@127.0.0.1/b?sig=SECRET",
        "error https://127.0.0.1/a failed https://127.0.0.1/b"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc retry https://user:PASS@127.0.0.1/b?sig=SECRET",
        "error https://127.0.0.1/a retry https://127.0.0.1/b"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc error user:PASS@127.0.0.1",
        "error https://127.0.0.1/a error *f690cae7c1865221@127.0.0.1"
    )]
    [InlineData(
        "error https://127.0.0.1/a?token=xx Failed to open",
        "error https://127.0.0.1/a Failed to open"
    )]
    [InlineData(
        "error https://127.0.0.1/a beta.v1 c/d?sig=SECRET",
        "error https://127.0.0.1/a beta.v1 c/d"
    )]
    [InlineData("error https:/user:PASS a.b word@127.0.0.1/x", "error https:/127.0.0.1/x")]
    [InlineData("error https://user:PASS a.b word@127.0.0.1/x", "error https://127.0.0.1/x")]
    [InlineData("error https://127.0.0.1/a?token=123; SECRET", "error https://127.0.0.1/a;")]
    [InlineData("error https://127.0.0.1/a?key=abc done", "error https://127.0.0.1/a done")]
    [InlineData("error https://127.0.0.1/a?x=abc HTTP 503", "error https://127.0.0.1/a HTTP 503")]
    [InlineData(
        "error https://127.0.0.1/a?x=abc status: timeout",
        "error https://127.0.0.1/a status: timeout"
    )]
    [InlineData("error https://127.0.0.1/a?x=abc done now", "error https://127.0.0.1/a done now")]
    [InlineData("error https://127.0.0.1/a?x=abc done.", "error https://127.0.0.1/a done.")]
    [InlineData("error https://127.0.0.1/a?x=abc DONE", "error https://127.0.0.1/a DONE")]
    [InlineData(
        "error https://127.0.0.1/a?sig=first HTTP 404",
        "error https://127.0.0.1/a HTTP 404"
    )]
    [InlineData(
        "error https://127.0.0.1/a?token=abc Failed to open",
        "error https://127.0.0.1/a Failed to open"
    )]
    [InlineData("error https://127.0.0.1/a?x=abc 503", "error https://127.0.0.1/a 503")]
    [InlineData("error C:pkg@v1.2/index.json", "error C:*e0ce1a7f3f76d7bf@v1.2/index.json")]
    [InlineData("error c:pkg@v1/index.json", "error c:*e0ce1a7f3f76d7bf@v1/index.json")]
    public void RedactText_RemovesLexicalSecretsAndKeepsDiagnostics(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactText(input));
    }

    [Fact]
    public void RedactText_HandlesDeepNestedHttpMarkersLinearly()
    {
        var text = "https://127.0.0.1/" + string.Concat(Enumerable.Repeat("http://a/", 8000)) + "z";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = Urls.RedactText(text);

        Assert.Equal(text, result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("C:dir/index.json")]
    [InlineData("C:/Dir/path")]
    [InlineData("c:pkg/v1/index.json")]
    [InlineData("C:\\pkg\\v1\\index.json")]
    [InlineData("d:/pkg@v1/index.json")]
    [InlineData("D:PKG/123/path")]
    [InlineData("C:first/a@v1/index.json")]
    [InlineData("C:second/a@v1/index.json")]
    [InlineData("foo//a@v1.2/#pkg")]
    public void RedactAddress_PreservesUnambiguousLocalPaths(string path)
    {
        Assert.Equal(path, Urls.RedactAddress(path));
    }

    [Theory]
    [InlineData("C:dir@localhost//a b", "C:*2b64c6d9afd8a34e@localhost//a b")]
    [InlineData("C:Dir@localhost/path", "C:*9c09272bdf8456ce@localhost/path")]
    [InlineData("c:pkg@v1/index.json", "c:*e0ce1a7f3f76d7bf@v1/index.json")]
    [InlineData("C:pkg@v1/index.json", "C:*e0ce1a7f3f76d7bf@v1/index.json")]
    [InlineData("C:pkg@v1.2/index.json", "C:*e0ce1a7f3f76d7bf@v1.2/index.json")]
    [InlineData("c:pkg@foo.bar/path", "c:*e0ce1a7f3f76d7bf@foo.bar/path")]
    [InlineData("c:pkg@localhost/path", "c:*e0ce1a7f3f76d7bf@localhost/path")]
    [InlineData("d:pkg@foo.bar/path", "d:*e0ce1a7f3f76d7bf@foo.bar/path")]
    [InlineData("D:PKG@123/path", "D:*45095df41e6342ca@123/path")]
    [InlineData("C:pkg@v1/a b#prod", "C:*e0ce1a7f3f76d7bf@v1/a b#*6754af9632a2745e")]
    [InlineData("foo//a@v1.2/#pkg", "foo//a@v1.2/#pkg")]
    public void RedactValueAndText_RedactDriveRelativeTokens(string path, string expected)
    {
        Assert.Equal(expected, Urls.RedactValue(path));
        Assert.Equal(expected, Urls.RedactText(path));
    }

    [Theory]
    [InlineData("\\\\127.0.0.1\\a?sig=SECRET", "\\\\127.0.0.1\\a")]
    [InlineData("u:PASS@127.0.0.1/a?sig=SECRET", "127.0.0.1/a")]
    [InlineData("u:PASS@intranet/a", "intranet/a")]
    [InlineData("u:PASS@localhost//a", "localhost//a")]
    [InlineData("C:dir@localhost//a b", "localhost//a b")]
    [InlineData("C:Dir@localhost/path", "localhost/path")]
    [InlineData("c:pkg@v1/index.json", "v1/index.json")]
    [InlineData("C:pkg@v1.2/index.json", "v1.2/index.json")]
    [InlineData("c:pkg@foo.bar/path", "foo.bar/path")]
    [InlineData("c:pkg@localhost/path", "localhost/path")]
    [InlineData("d:pkg@foo.bar/path", "foo.bar/path")]
    [InlineData("D:PKG@123/path", "123/path")]
    public void RedactUrlAddress_TreatsValueAsUrlWithoutLocalExemption(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactUrlAddress(input));
    }

    [Fact]
    public void RedactAddress_PreservesDriveRelativeLocalPathWithoutAtSign()
    {
        Assert.Equal("C:dir/index.json", Urls.RedactAddress("C:dir/index.json"));
        Assert.Equal("C:pkg/v1/index.json", Urls.RedactAddress("C:pkg/v1/index.json"));
        Assert.Equal("d:pkg/foo.bar/path", Urls.RedactAddress("d:pkg/foo.bar/path"));
        Assert.Equal("D:PKG/123/path", Urls.RedactAddress("D:PKG/123/path"));
    }

    [Theory]
    [InlineData("error u:PASS@intranet/a", "error u:*2f9acb02faa121bb@intranet/a")]
    [InlineData("error u:PASS@localhost//a", "error u:*2f9acb02faa121bb@localhost//a")]
    [InlineData("error c:pkg@foo.bar/path", "error c:*e0ce1a7f3f76d7bf@foo.bar/path")]
    [InlineData("error c:pkg@localhost/path", "error c:*e0ce1a7f3f76d7bf@localhost/path")]
    [InlineData("error d:pkg@foo.bar/path", "error d:*e0ce1a7f3f76d7bf@foo.bar/path")]
    [InlineData("error D:PKG@123/path", "error D:*45095df41e6342ca@123/path")]
    public void RedactText_RedactsDriveShapeCredentialsWithoutHostHeuristics(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
    }

    [Theory]
    [InlineData(
        "https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL",
        "https://127.0.0.1/my%20folder/pkg@v1/index.json"
    )]
    [InlineData("https://127.0.0.1/a /b?key=SECRET", "https://127.0.0.1/a%20/b")]
    [InlineData("error https://127.0.0.1/a?x=PREFIX{SECRETTAIL}", "error https://127.0.0.1/a")]
    [InlineData("http://user:PASS WORD@127.0.0.1/a?sig=SEC", "http://127.0.0.1/a")]
    [InlineData("https:/user:PASS WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a")]
    [InlineData("https:/user:PASS/PART/WORD@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a")]
    [InlineData("https:/user:PASS/@127.0.0.1/a?sig=SEC", "https:/127.0.0.1/a")]
    public void RedactValue_RedactsSpacePathsAndMalformedCredentials(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Fact]
    public void RedactUrlAddress_HandlesRepeatedPortColonsLinearly()
    {
        var input = "U:PASS@localhost" + string.Concat(Enumerable.Repeat(":1", 4000)) + "/a";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = Urls.RedactUrlAddress(input);

        Assert.Equal("localhost" + string.Concat(Enumerable.Repeat(":1", 4000)) + "/a", result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void Redact_Uri_PreservesEmbeddedPathAndStripsEmbeddedUserInfo()
    {
        Assert.Equal(
            "https://127.0.0.1/pkg%20http://AbCd:80/a",
            Urls.Redact(new Uri("https://127.0.0.1/pkg http://AbCd:80/a?sig=SECRET"))
        );
        Assert.Equal(
            "https://127.0.0.1/p%20https://127.0.0.1/b",
            Urls.Redact(new Uri("https://127.0.0.1/p%20https://user:PASS@127.0.0.1/b"))
        );
    }

    [Fact]
    public void RedactText_HandlesManyQuotedUrlsWithinTimeBound()
    {
        var text = string.Concat(
            Enumerable.Repeat("'https://user:PASS@127.0.0.1/a?sig=SECRET' ", 2000)
        );
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = Urls.RedactText(text);

        Assert.DoesNotContain("PASS", result);
        Assert.DoesNotContain("sig=SECRET", result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("u:PASS@intranet/a", "u:*2f9acb02faa121bb@intranet/a", "intranet/a")]
    [InlineData("u:pass@intranet/a", "u:*d74ff0ee8da3b980@intranet/a", "intranet/a")]
    [InlineData("u:PaSs@localhost//a", "u:*7fe5c8bddc3f2042@localhost//a", "localhost//a")]
    [InlineData("u:abc123@localhost/a", "u:*6ca13d52ca70c883@localhost/a", "localhost/a")]
    [InlineData("U:pAsS@intranet/a", "U:*1c56ad5dfa04aa85@intranet/a", "intranet/a")]
    [InlineData("u:pass@127.0.0.1/path", "u:*d74ff0ee8da3b980@127.0.0.1/path", "127.0.0.1/path")]
    [InlineData("d:pkg@foo.bar/path", "d:*e0ce1a7f3f76d7bf@foo.bar/path", "foo.bar/path")]
    [InlineData(
        "file:///user:PASS@localhost/a?sig=SECRET",
        "file:///localhost/a",
        "file:///localhost/a"
    )]
    [InlineData("file:///user:pass@localhost/a", "file:///localhost/a", "file:///localhost/a")]
    [InlineData(
        "FILE:///User:PaSs@localhost/a?sig=SECRET",
        "FILE:///localhost/a",
        "FILE:///localhost/a"
    )]
    [InlineData("file:///user:abc123@localhost/a", "file:///localhost/a", "file:///localhost/a")]
    public void Redaction_UsesUriStructureNotPasswordShape(
        string input,
        string addressExpected,
        string urlExpected
    )
    {
        Assert.Equal(addressExpected, Urls.RedactAddress(input));
        Assert.Equal(urlExpected, Urls.RedactUrlAddress(input));
        Assert.Equal(addressExpected, Urls.RedactValue(input));
        Assert.Equal(addressExpected, Urls.RedactText(input));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1/a failed user:PASS@127.0.0.1",
        "error https://127.0.0.1/a failed *f690cae7c1865221@127.0.0.1"
    )]
    [InlineData(
        "error https://127.0.0.1/a failed //user:PASS@127.0.0.1",
        "error https://127.0.0.1/a failed //127.0.0.1"
    )]
    [InlineData(
        "error https://127.0.0.1/a failed /user:PASS/WORD@127.0.0.1",
        "error https://127.0.0.1/a failed /*9013c76775d6931c@127.0.0.1"
    )]
    [InlineData(
        "error https://127.0.0.1/a failed u:Pass@localhost/a",
        "error https://127.0.0.1/a failed u:*ebdf8cc00bc4d9ce@localhost/a"
    )]
    public void RedactText_AndValue_RedactFollowingAddressTokensIndependently(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
        Assert.DoesNotContain("PASS", Urls.RedactText(input));
        Assert.DoesNotContain("WORD", Urls.RedactText(input));
    }

    [Theory]
    [InlineData(
        "https://127.0.0.1/a failed user:PASS@127.0.0.1",
        "https://127.0.0.1/a%20failed%20*f690cae7c1865221@127.0.0.1"
    )]
    [InlineData(
        "https://127.0.0.1/a //ACCESSKEY@localhost/a",
        "https://127.0.0.1/a%20//localhost/a"
    )]
    [InlineData(
        "https://127.0.0.1/a failed //user:PASS@127.0.0.1",
        "https://127.0.0.1/a%20failed%20//127.0.0.1"
    )]
    [InlineData(
        "https://127.0.0.1/a failed /user:PASS/WORD@127.0.0.1",
        "https://127.0.0.1/a%20failed%20/*9013c76775d6931c@127.0.0.1"
    )]
    [InlineData(
        "https://127.0.0.1/a failed u:Pass@localhost/a",
        "https://127.0.0.1/a%20failed%20u:*ebdf8cc00bc4d9ce@localhost/a"
    )]
    public void StructuredAddress_RedactsFollowingCredentialTokens(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactAddress(input));
        Assert.Equal(expected, Urls.RedactUrlAddress(input));
    }

    [Theory]
    [InlineData("error https://127.0.0.1/a?token=xx secret tail", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?token=xx secret done", "error https://127.0.0.1/a done")]
    [InlineData("error https://127.0.0.1/a?key=secret tail", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?x=abc Secrettail", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?x=abc done", "error https://127.0.0.1/a done")]
    [InlineData("error https://127.0.0.1/a?x=abc DONE", "error https://127.0.0.1/a DONE")]
    [InlineData(
        "error https://127.0.0.1/a?x=abc ECONNRESET",
        "error https://127.0.0.1/a ECONNRESET"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc status=404",
        "error https://127.0.0.1/a status=404"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc RetryLater",
        "error https://127.0.0.1/a RetryLater"
    )]
    [InlineData("error https://127.0.0.1/a?x=abc HTTP 503", "error https://127.0.0.1/a HTTP 503")]
    [InlineData(
        "error https://127.0.0.1/a?x=abc status: timeout",
        "error https://127.0.0.1/a status: timeout"
    )]
    public void RedactText_PreservesProseAfterQueryWithoutSpellingHeuristics(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Fact]
    public void RedactText_QueryRedactionStopsAtLineBoundary()
    {
        Assert.Equal(
            "error https://127.0.0.1/a\nnext line",
            Urls.RedactText("error https://127.0.0.1/a?token=secret\nnext line")
        );
    }

    [Theory]
    [InlineData("c:/PKG/foo.bar/index.json")]
    [InlineData("C:/pkg/123/path")]
    [InlineData("C:/DIR/local/path")]
    [InlineData("d:/PKG/foo.bar/index.json")]
    [InlineData("D:\\pkg\\123\\path")]
    public void RedactAddress_PreservesAbsoluteDrivePathsWithMixedCaseOrDigits(string path)
    {
        Assert.Equal(path, Urls.RedactAddress(path));
    }

    [Fact]
    public void Redaction_DoesNotCollideHttpPathContainingLibVersion()
    {
        const string index = "http://127.0.0.1/pkg/http://lib@v1/index.json";
        const string other = "http://127.0.0.1/pkg/http://v1/index.json";

        Assert.Equal(index, Urls.RedactAddress(index));
        Assert.Equal(index, Urls.RedactUrlAddress(index));
        Assert.Equal(index, Urls.RedactValue(index));
        Assert.Equal(index, Urls.RedactText(index));
        Assert.Equal(index, Urls.Redact(new Uri(index)));
        Assert.NotEqual(Urls.Redact(new Uri(index)), Urls.Redact(new Uri(other)));
    }

    [Fact]
    public void RedactText_HandlesMalformedQuotedPrefixesLinearly()
    {
        var text = string.Concat(Enumerable.Repeat("'http://a/x", 3200)) + "end";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = Urls.RedactText(text);

        Assert.Equal(text, result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("c:pass@intranet/a", "c:*d74ff0ee8da3b980@intranet/a", "intranet/a")]
    [InlineData("C:PASS@localhost//a", "C:*2f9acb02faa121bb@localhost//a", "localhost//a")]
    [InlineData("c:abc123@localhost/a", "c:*6ca13d52ca70c883@localhost/a", "localhost/a")]
    [InlineData("d:pkg@foo.bar/path", "d:*e0ce1a7f3f76d7bf@foo.bar/path", "foo.bar/path")]
    [InlineData("D:PKG@123/path", "D:*45095df41e6342ca@123/path", "123/path")]
    [InlineData("C:PASS@localhost//a#SECRET", "C:*2f9acb02faa121bb@localhost//a#*0917b13a9091915d", "localhost//a")]
    [InlineData("C:PASS@localhost//a?key=SECRET", "C:*2f9acb02faa121bb@localhost//a", "localhost//a")]
    public void Redaction_SingleLetterDriveShapeRedactsCredentialsInEveryField(
        string input,
        string expected,
        string urlExpected
    )
    {
        Assert.Equal(expected, Urls.RedactAddress(input));
        Assert.Equal(urlExpected, Urls.RedactUrlAddress(input));
        Assert.Equal(expected, Urls.RedactValue(input));
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal("error " + expected, Urls.RedactText("error " + input));
        Assert.Equal("error " + expected, Urls.RedactValue("error " + input));
    }

    [Theory]
    [InlineData("error https://user:abc word@127.0.0.1/a", "error https://127.0.0.1/a")]
    [InlineData("error https://user:123 word@127.0.0.1/a", "error https://127.0.0.1/a")]
    [InlineData("error https://user:123/ word@127.0.0.1/a", "error https://127.0.0.1/a")]
    [InlineData("error https://user:123 abc@localhost/a", "error https://localhost/a")]
    [InlineData("error https:/user:123 abc@localhost/a", "error https:/localhost/a")]
    public void RedactText_OpenCredentialIncludesNumericPassword(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Fact]
    public void Redaction_StripsColonlessEmbeddedAddressUserInfo()
    {
        const string input = "https://127.0.0.1/a https://ACCESSKEY@localhost/a";
        const string structured = "https://127.0.0.1/a%20https://localhost/a";

        Assert.Equal(structured, Urls.RedactAddress(input));
        Assert.Equal(structured, Urls.RedactUrlAddress(input));
        Assert.Equal(structured, Urls.RedactValue(input));
        Assert.Equal(structured, Urls.Redact(new Uri(input)));
        Assert.Equal("https://127.0.0.1/a https://localhost/a", Urls.RedactText(input));
    }

    [Theory]
    [InlineData("https://127.0.0.1/pkg:channel@preview/index.json", "https://127.0.0.1/pkg:channel@preview/index.json")]
    [InlineData("https://127.0.0.1/a:b@c/d", "https://127.0.0.1/a:b@c/d")]
    [InlineData("https://127.0.0.1/a%20b:c@d/q", "https://127.0.0.1/a%20b:*2e7d2c03a9507ae2@d/q")]
    [InlineData("http://127.0.0.1/pkg/http://lib:1@v1/index.json", "http://127.0.0.1/pkg/http://lib:1@v1/index.json")]
    [InlineData("http://127.0.0.1/pkg/http://lib@v1/index.json", "http://127.0.0.1/pkg/http://lib@v1/index.json")]
    public void Redaction_PreservesLegalHttpPathAtAndColonSegments(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactAddress(input));
        Assert.Equal(expected, Urls.RedactUrlAddress(input));
        Assert.Equal(expected, Urls.RedactValue(input));
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.Redact(new Uri(input)));
    }

    [Fact]
    public void Redaction_StructuredQueryWithWhitespacePreservesFollowingAddressInText()
    {
        const string input = "https://127.0.0.1/a?sig=first https://localhost/SECRET";

        Assert.Equal("https://127.0.0.1/a", Urls.RedactAddress(input));
        Assert.Equal("https://127.0.0.1/a", Urls.RedactUrlAddress(input));
        Assert.Equal("https://127.0.0.1/a", Urls.RedactValue(input));
        Assert.Equal("https://127.0.0.1/a https://localhost/SECRET", Urls.RedactText(input));
    }

    [Theory]
    [InlineData("error https://127.0.0.1/a?token=123 SECRET")]
    [InlineData("error https://127.0.0.1/a?sig=first moreSecret")]
    [InlineData("error https://127.0.0.1/a?token=xx secret tail")]
    [InlineData("error https://127.0.0.1/a?token=123 secret tail")]
    [InlineData("error https://127.0.0.1/a?key=secret tail")]
    [InlineData("error https://127.0.0.1/a?x=abc Secrettail")]
    [InlineData("error https://127.0.0.1/a?token=xx SECRETTAIL")]
    public void RedactText_RedactsWhitespaceQuerySecretTails(string input)
    {
        var result = Urls.RedactText(input);

        Assert.Equal("error https://127.0.0.1/a", result);
        Assert.Equal(result, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1:8080 failed @alice",
        "error https://127.0.0.1:8080/ failed @alice"
    )]
    [InlineData(
        "error https://127.0.0.1:8080/ Failed to open pkg@v1.2",
        "error https://127.0.0.1:8080/ Failed to open pkg@v1.2"
    )]
    [InlineData(
        "error https://127.0.0.1:8080 failed https://user:PASS@localhost/b",
        "error https://127.0.0.1:8080/ failed https://localhost/b"
    )]
    [InlineData(
        "error https://127.0.0.1:8080 HTTP 503 retry https://127.0.0.1/a@v1",
        "error https://127.0.0.1:8080/ HTTP 503 retry https://127.0.0.1/a@v1"
    )]
    [InlineData("error https://user:PASS/WORD abc@127.0.0.1/a", "error https://127.0.0.1/a")]
    public void RedactText_DoesNotTreatHostPortAsOpenCredential(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
        Assert.DoesNotContain("PASS", Urls.RedactText(input));
        Assert.DoesNotContain("WORD", Urls.RedactText(input));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1/a?token=abc https://127.0.0.1/b",
        "error https://127.0.0.1/a https://127.0.0.1/b"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc https://127.0.0.1/b https://localhost/SECRET",
        "error https://127.0.0.1/a https://127.0.0.1/b https://localhost/SECRET"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc other https://localhost/SECRET",
        "error https://127.0.0.1/a https://localhost/SECRET"
    )]
    public void RedactText_QueryTailPreservesEachFollowingAddress(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
        Assert.Equal(input.Split("http").Length - 1, expected.Split("http").Length - 1);
    }

    [Theory]
    [InlineData("http://127.0.0.1/pkg:channel/v@preview/index.json", "http://127.0.0.1/pkg:channel/v@preview/index.json")]
    [InlineData("http://127.0.0.1/a%20http://lib:1@v1/path", "http://127.0.0.1/a%20http://*995f3e6ee9fe7888@v1/path")]
    [InlineData("http://127.0.0.1/pkg/http://lib:1@v1/index.json", "http://127.0.0.1/pkg/http://lib:1@v1/index.json")]
    [InlineData("http://127.0.0.1/a%20p:q@v1/index.json", "http://127.0.0.1/a%20p:*8e35c2cd3bf6641b@v1/index.json")]
    public void Redaction_PreservesLegalHttpPathsAcrossSegmentsAndEncodedSpace(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactAddress(input));
        Assert.Equal(expected, Urls.RedactUrlAddress(input));
        Assert.Equal(expected, Urls.RedactValue(input));
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.Redact(new Uri(input)));
    }

    [Theory]
    [InlineData(
        "http://127.0.0.1/pkg:channel/v@preview/index.json",
        "http://127.0.0.1/preview/index.json"
    )]
    [InlineData("http://127.0.0.1/a%20http://lib:1@v1/path", "http://127.0.0.1/a%20http://v1/path")]
    public void Redaction_DoesNotCollideLegalHttpPaths(string first, string second)
    {
        Assert.NotEqual(Urls.RedactAddress(first), Urls.RedactAddress(second));
        Assert.NotEqual(Urls.RedactUrlAddress(first), Urls.RedactUrlAddress(second));
        Assert.NotEqual(Urls.RedactValue(first), Urls.RedactValue(second));
        Assert.NotEqual(Urls.RedactText(first), Urls.RedactText(second));
        Assert.NotEqual(Urls.Redact(new Uri(first)), Urls.Redact(new Uri(second)));
    }

    [Fact]
    public void RedactText_PreservesNotFoundDiagnosticAfterQuery()
    {
        const string input = "error https://127.0.0.1/a?token=123 SECRET not found";

        Assert.Equal("error https://127.0.0.1/a not found", Urls.RedactText(input));
        Assert.Equal("error https://127.0.0.1/a not found", Urls.RedactValue(input));
    }

    [Fact]
    public void RedactText_HandlesManyQueryUrlsWithinTimeBound()
    {
        var text = string.Concat(Enumerable.Repeat("http://a/a?q=x ", 4000));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = Urls.RedactText(text);

        Assert.Equal(string.Join(" ", Enumerable.Repeat("http://a/a", 4000)), result);
        Assert.DoesNotContain("q=x", result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void RedactText_HandlesManyOpenCredentialsWithinTimeBound()
    {
        var text = string.Concat(Enumerable.Repeat("http://a:pass ", 4000));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = Urls.RedactText(text);

        Assert.Equal(string.Concat(Enumerable.Repeat("http://a:pass ", 4000)), result);
        Assert.Equal(4000, result.Split("http://a:pass").Length - 1);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(
        "https://127.0.0.1/a https://ACCESSKEY@intranet/a",
        "https://127.0.0.1/a%20https://intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a //ACCESSKEY@intranet/a",
        "https://127.0.0.1/a%20//intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a user:PASS@internal/a",
        "https://127.0.0.1/a%20*f690cae7c1865221@internal/a"
    )]
    [InlineData(
        "https://127.0.0.1/a https://user:PASS@内部/a",
        "https://127.0.0.1/a%20https://%E5%86%85%E9%83%A8/a"
    )]
    [InlineData(
        "https://127.0.0.1/a //ACCESSKEY@localhost/a/http://x/b",
        "https://127.0.0.1/a%20//localhost/a/http://x/b"
    )]
    public void RedactAddress_StripsEmbeddedUserInfoRegardlessOfHostShape(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactAddress(input));
        Assert.Equal(expected, Urls.RedactUrlAddress(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData("http://127.0.0.1/pkg:channel/v@preview.org/index.json", "http://127.0.0.1/pkg:channel/v@preview.org/index.json")]
    [InlineData("http://127.0.0.1/a%20http://lib:1@v1.net/path", "http://127.0.0.1/a%20http://*995f3e6ee9fe7888@v1.net/path")]
    [InlineData("https://127.0.0.1/a%20https://lib:1@v1.net/path", "https://127.0.0.1/a%20https://*995f3e6ee9fe7888@v1.net/path")]
    [InlineData("http://127.0.0.1/pkg/http://lib:1@v1.net/index.json", "http://127.0.0.1/pkg/http://lib:1@v1.net/index.json")]
    public void Redaction_PreservesHostLikePathDataAfterAtSign(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactAddress(input));
        Assert.Equal(expected, Urls.RedactUrlAddress(input));
        Assert.Equal(expected, Urls.RedactValue(input));
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.Redact(new Uri(input)));
    }

    [Theory]
    [InlineData("http://127.0.0.1/pkg:channel/v@preview.org/index.json", "http://127.0.0.1/preview.org/index.json")]
    [InlineData("http://127.0.0.1/a%20http://lib:1@v1.net/path", "http://127.0.0.1/a%20http://v1.net/path")]
    public void Redaction_DoesNotCollideHostLikeLegalPaths(string first, string second)
    {
        Assert.NotEqual(Urls.RedactAddress(first), Urls.RedactAddress(second));
        Assert.NotEqual(Urls.RedactUrlAddress(first), Urls.RedactUrlAddress(second));
        Assert.NotEqual(Urls.RedactValue(first), Urls.RedactValue(second));
        Assert.NotEqual(Urls.RedactText(first), Urls.RedactText(second));
        Assert.NotEqual(Urls.Redact(new Uri(first)), Urls.Redact(new Uri(second)));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1/a?x=abc statusKey=SECRETVALUE",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc statusSecret",
        "error https://127.0.0.1/a"
    )]
    [InlineData("error https://127.0.0.1/a?x=abc 321 SECRET", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?x=abc 401 Hidden", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?x=abc error secret", "error https://127.0.0.1/a")]
    [InlineData(
        "error https://127.0.0.1/a?x=abc error secret tail",
        "error https://127.0.0.1/a"
    )]
    [InlineData("error https://127.0.0.1/a?x=abc failure secret", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?x=abc timeout secret", "error https://127.0.0.1/a")]
    [InlineData(
        "error https://127.0.0.1/a?x=abc ECONNREFUSED",
        "error https://127.0.0.1/a ECONNREFUSED"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc timed out",
        "error https://127.0.0.1/a timed out"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc Permission denied",
        "error https://127.0.0.1/a Permission denied"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc DNS lookup failed",
        "error https://127.0.0.1/a DNS lookup failed"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc 密码SECRET",
        "error https://127.0.0.1/a"
    )]
    public void RedactText_QueryTailKeepsDiagnosticsWithoutDroppingSecrets(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData(
        "error https://intranet:8080 failed @alice",
        "error https://intranet:8080/ failed @alice"
    )]
    [InlineData(
        "error https://intranet:8080 Failed to open pkg@v1.2",
        "error https://intranet:8080/ Failed to open pkg@v1.2"
    )]
    [InlineData(
        "error https://[::1]:8080 failed @alice",
        "error https://[::1]:8080/ failed @alice"
    )]
    [InlineData(
        "error https://[::1]:8080 failed https://user:PASS@localhost/b",
        "error https://[::1]:8080/ failed https://localhost/b"
    )]
    public void RedactText_ProtectsSingleLabelAndIpv6HostPorts(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1/a?x=abc \"https://localhost/b\"",
        "error https://127.0.0.1/a \"https://localhost/b\""
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc (https://localhost/b)",
        "error https://127.0.0.1/a (https://localhost/b)"
    )]
    public void RedactText_QueryTailPreservesWrappedFollowingAddresses(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Fact]
    public void RedactAddress_StripsColonCredentialInDriveAbsolutePath()
    {
        Assert.Equal("C:/127.0.0.1/q", Urls.RedactAddress("C:/user:PASS@127.0.0.1/q?key=SEC"));
        Assert.Equal("C:/127.0.0.1/q", Urls.RedactUrlAddress("C:/user:PASS@127.0.0.1/q?key=SEC"));
        Assert.Equal(
            "C:/127.0.0.1/q",
            Urls.RedactValue("C:/user:PASS@127.0.0.1/q?key=SEC")
        );
    }

    [Theory]
    [InlineData(
        "https://127.0.0.1/a http://ACCESSKEY@intranet/a",
        "https://127.0.0.1/a%20http://intranet/a",
        "https://127.0.0.1/a http://intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a https://ACCESSKEY:p@intranet/a",
        "https://127.0.0.1/a%20https://intranet/a",
        "https://127.0.0.1/a https://intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a ACCESSKEY:p@internal/a",
        "https://127.0.0.1/a%20*a20d3d7464816589@internal/a",
        "https://127.0.0.1/a *a20d3d7464816589@internal/a"
    )]
    [InlineData(
        "https://127.0.0.1/a https://ACCESSKEY:@[::1]/a",
        "https://127.0.0.1/a%20https://[::1]/a",
        "https://127.0.0.1/a https://[::1]/a"
    )]
    [InlineData(
        "https://127.0.0.1/a user:PASS@intranet/a/http://x/b",
        "https://127.0.0.1/a%20*f690cae7c1865221@intranet/a/http://x/b",
        "https://127.0.0.1/a *f690cae7c1865221@intranet/a/http://x/b"
    )]
    public void Redaction_StripsEmbeddedAuthorityUserInfoRegardlessOfSchemeOrPassword(
        string input,
        string structuredExpected,
        string textExpected
    )
    {
        Assert.Equal(structuredExpected, Urls.RedactAddress(input));
        Assert.Equal(structuredExpected, Urls.RedactUrlAddress(input));
        Assert.Equal(textExpected, Urls.RedactText(input));
        Assert.Equal(structuredExpected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData(
        "http://127.0.0.1/pkg:channel/v@localhost/index.json",
        "http://127.0.0.1/localhost/index.json"
    )]
    [InlineData(
        "http://127.0.0.1/a%20http://lib:12@v1.net/path",
        "http://127.0.0.1/a%20http://v1.net/path"
    )]
    [InlineData(
        "http://127.0.0.1/pkg/https://lib@v1/index.json",
        "http://127.0.0.1/pkg/https://v1/index.json"
    )]
    public void Redaction_PreservesDistinctLegalPathData(string first, string second)
    {
        var firstRedacted = first.Contains("%20", StringComparison.Ordinal)
            ? "http://127.0.0.1/a%20http://*c63ec8b2409dc67b@v1.net/path"
            : first;
        Assert.Equal(firstRedacted, Urls.RedactAddress(first));
        Assert.Equal(firstRedacted, Urls.RedactUrlAddress(first));
        Assert.Equal(firstRedacted, Urls.RedactValue(first));
        Assert.Equal(firstRedacted, Urls.RedactText(first));
        Assert.Equal(firstRedacted, Urls.Redact(new Uri(first)));
        Assert.NotEqual(Urls.RedactAddress(first), Urls.RedactAddress(second));
        Assert.NotEqual(Urls.RedactUrlAddress(first), Urls.RedactUrlAddress(second));
        Assert.NotEqual(Urls.RedactValue(first), Urls.RedactValue(second));
        Assert.NotEqual(Urls.RedactText(first), Urls.RedactText(second));
        Assert.NotEqual(Urls.Redact(new Uri(first)), Urls.Redact(new Uri(second)));
    }

    [Theory]
    [InlineData(
        "error https://intranet:8080 pkg@v1.2",
        "error https://intranet:8080/ pkg@v1.2"
    )]
    [InlineData(
        "error https://[::1]:8080 https://user:PASS@localhost/b",
        "error https://[::1]:8080/ https://localhost/b"
    )]
    [InlineData(
        "error https://127.0.0.1:8080/a http://u:p@localhost/b",
        "error https://127.0.0.1:8080/a http://localhost/b"
    )]
    public void RedactText_DoesNotSwallowCompleteAuthorityForNextAtToken(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1/a?x=abc,https://localhost/b",
        "error https://127.0.0.1/a,https://localhost/b"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc ,https://localhost/b.",
        "error https://127.0.0.1/a ,https://localhost/b."
    )]
    public void RedactText_QueryTailPreservesFollowingAddressAfterSeparator(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData("error https://127.0.0.1/a?x=abc status=SECRETVALUE", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?x=abc 401 -SECRET", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?x=abc dns SECRET", "error https://127.0.0.1/a")]
    public void RedactText_QueryTailHidesSensitiveMarkersAfterAmbiguousStarts(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1/a?x=abc TLS handshake failed",
        "error https://127.0.0.1/a TLS handshake failed"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc network unreachable",
        "error https://127.0.0.1/a network unreachable"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc broken pipe",
        "error https://127.0.0.1/a broken pipe"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc bad gateway",
        "error https://127.0.0.1/a bad gateway"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc bad certificate chain",
        "error https://127.0.0.1/a bad certificate chain"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc unexpected EOF",
        "error https://127.0.0.1/a unexpected EOF"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc authentication required",
        "error https://127.0.0.1/a authentication required"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc name resolution failed",
        "error https://127.0.0.1/a name resolution failed"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc remote end closed connection",
        "error https://127.0.0.1/a remote end closed connection"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc upstream unavailable",
        "error https://127.0.0.1/a upstream unavailable"
    )]
    public void RedactText_QueryTailPreservesMultiWordDiagnostics(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1/a?x=abc done SECRET@account",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc failed SECRET@account",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc timeout KEY=SECRET@account",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc failed (SECRET@account)",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc done SECRET@x/a",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc error SECRET@",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc failed @alice",
        "error https://127.0.0.1/a failed @alice"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc unexpected EOF",
        "error https://127.0.0.1/a unexpected EOF"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc authentication required",
        "error https://127.0.0.1/a authentication required"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc name resolution failed",
        "error https://127.0.0.1/a name resolution failed"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc remote end closed connection",
        "error https://127.0.0.1/a remote end closed connection"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc upstream unavailable",
        "error https://127.0.0.1/a upstream unavailable"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc done SECRET@account",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc failed SECRET@account",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc timeout KEY=SECRET@account",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc failed (SECRET@account)",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc done SECRET@x/a",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc error SECRET@",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc failed @alice",
        "error https://127.0.0.1/a failed @alice"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc unexpected EOF",
        "error https://127.0.0.1/a unexpected EOF"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc authentication required",
        "error https://127.0.0.1/a authentication required"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc name resolution failed",
        "error https://127.0.0.1/a name resolution failed"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc remote end closed connection",
        "error https://127.0.0.1/a remote end closed connection"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc upstream unavailable",
        "error https://127.0.0.1/a upstream unavailable"
    )]
    public void RedactText_FragmentTailValidatesStructuredSuffixWords(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1/a?x=abc SECRET failed",
        "error https://127.0.0.1/a failed"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc SECRET error",
        "error https://127.0.0.1/a error"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc SECRET timeout",
        "error https://127.0.0.1/a timeout"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc SECRET expired",
        "error https://127.0.0.1/a expired"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc ABC123_X-7 denied",
        "error https://127.0.0.1/a denied"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc SeCrEt error",
        "error https://127.0.0.1/a error"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc TOKEN secret lost",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc SECRET failed",
        "error https://127.0.0.1/a failed"
    )]
    public void RedactText_QueryTailRequiresDiagnosticVocabularyBeforeFailureSuffix(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Fact]
    public void RedactText_HandlesUnicodeWhitespaceQueryTailLinearly()
    {
        var input = "error path?q=x " + string.Concat(Enumerable.Repeat("x\u00A0", 8000));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = Urls.RedactText(input);

        Assert.Equal("error path", result);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(1500));
    }

    [Theory]
    [InlineData(
        "https://127.0.0.1/a /user:PASS@intranet/a",
        "https://127.0.0.1/a%20/*f690cae7c1865221@intranet/a",
        "https://127.0.0.1/a /*f690cae7c1865221@intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a u:PASS@intranet/a",
        "https://127.0.0.1/a%20u:*2f9acb02faa121bb@intranet/a",
        "https://127.0.0.1/a u:*2f9acb02faa121bb@intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a //intranet/path/http://user:PASS@localhost/a",
        "https://127.0.0.1/a%20//intranet/path/http://localhost/a",
        "https://127.0.0.1/a //intranet/path/http://localhost/a"
    )]
    [InlineData(
        "https://127.0.0.1/a //ACCESSKEY@x/http://user:p@localhost/a",
        "https://127.0.0.1/a%20//x/http://localhost/a",
        "https://127.0.0.1/a //x/http://localhost/a"
    )]
    [InlineData(
        "https://127.0.0.1/a //ACCESSKEY@x/http://ACCESSKEY@localhost/a",
        "https://127.0.0.1/a%20//x/http://localhost/a",
        "https://127.0.0.1/a //x/http://localhost/a"
    )]
    [InlineData(
        "https://127.0.0.1/a u:PASS@x/a",
        "https://127.0.0.1/a%20u:*2f9acb02faa121bb@x/a",
        "https://127.0.0.1/a u:*2f9acb02faa121bb@x/a"
    )]
    [InlineData(
        "https://127.0.0.1/a u:PASS@intranet:8080/a",
        "https://127.0.0.1/a%20u:*2f9acb02faa121bb@intranet:8080/a",
        "https://127.0.0.1/a u:*2f9acb02faa121bb@intranet:8080/a"
    )]
    [InlineData(
        "https://127.0.0.1/a /user:PASS@x/a",
        "https://127.0.0.1/a%20/*f690cae7c1865221@x/a",
        "https://127.0.0.1/a /*f690cae7c1865221@x/a"
    )]
    [InlineData(
        "https://127.0.0.1/a /u:PASS@x/a",
        "https://127.0.0.1/a%20/*4864f3345929d0c8@x/a",
        "https://127.0.0.1/a /*4864f3345929d0c8@x/a"
    )]
    [InlineData(
        "https://127.0.0.1/a /dir/u:ACCESSKEY@x/a",
        "https://127.0.0.1/a%20/dir/*92c1d6f7b11f2987@x/a",
        "https://127.0.0.1/a /dir/*92c1d6f7b11f2987@x/a"
    )]
    [InlineData(
        "https://127.0.0.1/a u:p@x/a",
        "https://127.0.0.1/a%20u:*148de9c5a7a44d19@x/a",
        "https://127.0.0.1/a u:*148de9c5a7a44d19@x/a"
    )]
    [InlineData(
        "https://127.0.0.1/a /u:PASS@x/a/b",
        "https://127.0.0.1/a%20/*4864f3345929d0c8@x/a/b",
        "https://127.0.0.1/a /*4864f3345929d0c8@x/a/b"
    )]
    [InlineData(
        "https://127.0.0.1/a /u:PASS@x:80/a",
        "https://127.0.0.1/a%20/*4864f3345929d0c8@x:80/a",
        "https://127.0.0.1/a /*4864f3345929d0c8@x:80/a"
    )]
    [InlineData(
        "https://127.0.0.1/a /u:PASS@xx/a",
        "https://127.0.0.1/a%20/*4864f3345929d0c8@xx/a",
        "https://127.0.0.1/a /*4864f3345929d0c8@xx/a"
    )]
    [InlineData(
        "https://127.0.0.1/a /user:PASS@intranet:8080/a",
        "https://127.0.0.1/a%20/*f690cae7c1865221@intranet:8080/a",
        "https://127.0.0.1/a /*f690cae7c1865221@intranet:8080/a"
    )]
    [InlineData(
        "https://127.0.0.1/a u:PASS@内部/a",
        "https://127.0.0.1/a%20u:*2f9acb02faa121bb@%E5%86%85%E9%83%A8/a",
        "https://127.0.0.1/a u:*2f9acb02faa121bb@内部/a"
    )]
    [InlineData(
        "https://127.0.0.1/a /user:PASS@内部/a",
        "https://127.0.0.1/a%20/*f690cae7c1865221@%E5%86%85%E9%83%A8/a",
        "https://127.0.0.1/a /*f690cae7c1865221@内部/a"
    )]
    [InlineData(
        "https://127.0.0.1/a%20b/../c http://user:PASS@intranet/a",
        "https://127.0.0.1/c%20http://intranet/a",
        "https://127.0.0.1/c http://intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/a\thttp://user:PASS@intranet/a",
        "https://127.0.0.1/a%09http://intranet/a",
        "https://127.0.0.1/a\thttp://intranet/a"
    )]
    public void Redaction_StripsEmbeddedCredentialsAcrossPathBranches(
        string input,
        string structuredExpected,
        string textExpected
    )
    {
        Assert.Equal(structuredExpected, Urls.RedactAddress(input));
        Assert.Equal(structuredExpected, Urls.RedactUrlAddress(input));
        Assert.Equal(structuredExpected, Urls.RedactValue(input));
        Assert.Equal(textExpected, Urls.RedactText(input));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1/a?x=abc status=401 SECRET",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a#x=abc HTTP 12345 SECRET",
        "error https://127.0.0.1/a"
    )]
    [InlineData("error https://127.0.0.1/a?x=abc status SECRET", "error https://127.0.0.1/a")]
    [InlineData("error https://127.0.0.1/a?x=abc error SECRET", "error https://127.0.0.1/a")]
    [InlineData(
        "error https://127.0.0.1/a?x=abc status: timeout SECRET",
        "error https://127.0.0.1/a"
    )]
    public void RedactText_QueryTailRequiresDiagnosticSuffixToEndLine(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData(
        "error https://intranet:8080 pkg@v1.2/bin",
        "error https://intranet:8080/ pkg@v1.2/bin"
    )]
    [InlineData(
        "error https://[::1]:8080 (https://user:PASS@localhost/b)",
        "error https://[::1]:8080/ (https://localhost/b)"
    )]
    public void RedactText_HostPortDoesNotSwallowNextWrappedOrPathToken(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1/a?x=abc certificate expired",
        "error https://127.0.0.1/a certificate expired"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc host not found",
        "error https://127.0.0.1/a host not found"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc read failed",
        "error https://127.0.0.1/a read failed"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc HTTP 503",
        "error https://127.0.0.1/a HTTP 503"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc status=401",
        "error https://127.0.0.1/a status=401"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc Status=401",
        "error https://127.0.0.1/a Status=401"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc connection reset by peer",
        "error https://127.0.0.1/a connection reset by peer"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc CONNECTION RESET BY PEER",
        "error https://127.0.0.1/a CONNECTION RESET BY PEER"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc SSL certificate verification failed",
        "error https://127.0.0.1/a SSL certificate verification failed"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc invalid signature",
        "error https://127.0.0.1/a invalid signature"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc failed to open",
        "error https://127.0.0.1/a failed to open"
    )]
    public void RedactText_QueryTailPreservesOrdinaryDiagnostics(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData("HTTP 503")]
    [InlineData("status=401")]
    [InlineData("connection reset by peer")]
    [InlineData("SSL certificate verification failed")]
    [InlineData("invalid signature")]
    [InlineData("certificate expired")]
    [InlineData("host not found")]
    [InlineData("read failed")]
    [InlineData("failed to open")]
    [InlineData("status: timeout")]
    public void RedactText_QueryTailPreservesDiagnosticsInsideWrappedMessages(string tail)
    {
        var input = $"source 'error https://127.0.0.1/a?x=abc {tail}' not found";
        var expected = $"source 'error https://127.0.0.1/a {tail}' not found";

        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [InlineData("error secret")]
    [InlineData("error secret tail")]
    [InlineData("failure secret")]
    [InlineData("timeout secret")]
    [InlineData("status=401 SECRET")]
    [InlineData("error SECRET")]
    public void RedactText_QueryTailHidesSecretsInsideWrappedMessages(string tail)
    {
        var input = $"source 'error https://127.0.0.1/a?x=abc {tail}' not found";
        const string expected = "source 'error https://127.0.0.1/a' not found";

        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Fact]
    public void RedactText_QueryTailPreservesClosingQuoteAroundSecret()
    {
        const string input = "source 'error https://127.0.0.1/a?x=abc SECRET' not found";
        const string expected = "source 'error https://127.0.0.1/a' not found";

        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
        Assert.Equal(
            "source 'error https://intranet:8080/ pkg@v1.2/bin' not found",
            Urls.RedactText(
                "source 'error https://intranet:8080 pkg@v1.2/bin?sig=SECRET' not found"
            )
        );
    }

    [Fact]
    public void Redaction_PreservesDistinctLegalPathDataAfterNormalization()
    {
        const string withAt =
            "https://127.0.0.1/a b/../c%20http://lib:12@v1.net/path";
        const string plain = "https://127.0.0.1/a b/../c%20http://v1.net/path";
        const string withAtLabel =
            "https://127.0.0.1/a b/../c%20http://lib@v1/path";
        const string plainLabel = "https://127.0.0.1/a b/../c%20http://v1/path";

        Assert.Equal(
            "https://127.0.0.1/c%20http://*c63ec8b2409dc67b@v1.net/path",
            Urls.RedactAddress(withAt)
        );
        Assert.Equal("https://127.0.0.1/c%20http://v1.net/path", Urls.RedactAddress(plain));
        Assert.Equal(
            "https://127.0.0.1/c%20http://*76b5a357391276b2@v1/path",
            Urls.RedactAddress(withAtLabel)
        );
        Assert.Equal("https://127.0.0.1/c%20http://v1/path", Urls.RedactAddress(plainLabel));

        Assert.NotEqual(Urls.RedactAddress(withAt), Urls.RedactAddress(plain));
        Assert.NotEqual(Urls.RedactUrlAddress(withAt), Urls.RedactUrlAddress(plain));
        Assert.NotEqual(Urls.RedactValue(withAt), Urls.RedactValue(plain));
        Assert.NotEqual(Urls.Redact(new Uri(withAt)), Urls.Redact(new Uri(plain)));
        Assert.NotEqual(Urls.RedactAddress(withAtLabel), Urls.RedactAddress(plainLabel));
        Assert.NotEqual(Urls.RedactUrlAddress(withAtLabel), Urls.RedactUrlAddress(plainLabel));
        Assert.NotEqual(Urls.RedactValue(withAtLabel), Urls.RedactValue(plainLabel));
        Assert.NotEqual(Urls.Redact(new Uri(withAtLabel)), Urls.Redact(new Uri(plainLabel)));
    }

    [Theory]
    [InlineData("/pkg:channel/v@localhost/index.json a", "/pkg:channel/v@localhost/index.json%20a")]
    [InlineData("/localhost/index.json a", "/localhost/index.json%20a")]
    [InlineData("/a%20http://lib:12@v1.net/path a", "/a%20http://*c63ec8b2409dc67b@v1.net/path%20a")]
    [InlineData("/a%20http://v1.net/path a", "/a%20http://v1.net/path%20a")]
    [InlineData("/a%20//lib@v1/a", "/a%20//*76b5a357391276b2@v1/a")]
    [InlineData("/a%20//v1/a", "/a%20//v1/a")]
    public void Redaction_PreservesPathTokensRegardlessOfWhitespaceElsewhere(string path, string expected)
    {
        var input = "http://127.0.0.1" + path;
        expected = "http://127.0.0.1" + expected;

        Assert.Equal(expected, Urls.RedactAddress(input));
        Assert.Equal(expected, Urls.RedactUrlAddress(input));
        Assert.Equal(expected, Urls.RedactValue(input));
        Assert.Equal(expected, Urls.Redact(new Uri(input)));
    }

    [Fact]
    public void Redaction_PreservesDistinctPathsAfterTrailingWhitespace()
    {
        const string withAt = "http://127.0.0.1/pkg:channel/v@localhost/index.json a";
        const string withoutAt = "http://127.0.0.1/localhost/index.json a";
        const string libVersion = "http://127.0.0.1/a%20http://lib:12@v1.net/path a";
        const string plainVersion = "http://127.0.0.1/a%20http://v1.net/path a";
        const string protocolRelative = "http://127.0.0.1/a%20//lib@v1/a";
        const string plainProtocolRelative = "http://127.0.0.1/a%20//v1/a";

        Assert.NotEqual(Urls.RedactAddress(withAt), Urls.RedactAddress(withoutAt));
        Assert.NotEqual(Urls.RedactAddress(libVersion), Urls.RedactAddress(plainVersion));
        Assert.NotEqual(
            Urls.RedactAddress(protocolRelative),
            Urls.RedactAddress(plainProtocolRelative)
        );
        Assert.Equal(
            "http://127.0.0.1/a%20//*76b5a357391276b2@v1/a",
            Urls.RedactAddress(protocolRelative)
        );
    }

    [Fact]
    public void RedactText_HandlesAdjacentCommaSeparatedQueryAddressesLinearly()
    {
        var input = string.Concat(Enumerable.Repeat("http://a/a?q=x,", 16000));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = Urls.RedactText(input);

        Assert.Equal(string.Concat(Enumerable.Repeat("http://a/a,", 16000)), result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [WindowsFact]
    public void RedactAddress_MasksDriveRelativePathWithAtSignRegardlessOfFilesystemState()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var relative = $"C:pass@intranet/{suffix}/index.json";
        var expected = $"C:*d74ff0ee8da3b980@intranet/{suffix}/index.json";
        var urlExpected = $"intranet/{suffix}/index.json";
        var resolved = Path.GetFullPath(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(resolved)!);
        try
        {
            File.WriteAllText(resolved, "{}");
            Assert.Equal(expected, Urls.RedactAddress(relative));
            Assert.Equal(urlExpected, Urls.RedactUrlAddress(relative));
            Assert.Equal(expected, Urls.RedactValue(relative));
            Assert.Equal(expected, Urls.RedactText(relative));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(resolved)!, recursive: true);
        }

        Assert.Equal(expected, Urls.RedactAddress(relative));
        Assert.Equal("C:*2f9acb02faa121bb@localhost//a#*0917b13a9091915d", Urls.RedactAddress("C:PASS@localhost//a#SECRET"));
        Assert.Equal("C:*2f9acb02faa121bb@localhost//a", Urls.RedactAddress("C:PASS@localhost//a?key=SECRET"));
        Assert.Equal("localhost//a", Urls.RedactUrlAddress("C:PASS@localhost//a#SECRET"));
        Assert.Equal("C:*2f9acb02faa121bb@localhost//a#*0917b13a9091915d", Urls.RedactValue("C:PASS@localhost//a#SECRET"));
        Assert.Equal("C:*2f9acb02faa121bb@localhost//a#*0917b13a9091915d", Urls.RedactText("C:PASS@localhost//a#SECRET"));
        Assert.Equal(
            "C:/127.0.0.1/q",
            Urls.RedactAddress("C:/user:PASS@127.0.0.1/q?key=SECRET")
        );
    }

    [Fact]
    public void Redaction_ExhaustedPrivateUseQueryMarkersStillMaskEmbeddedHttpUserInfo()
    {
        var pad = string.Concat(Enumerable.Range(0xE000, 0x1900).Select(i => (char)i));
        var input = "https://127.0.0.1/a https://user:PASS@localhost/q?pad=" + pad;
        const string expected = "https://127.0.0.1/a%20https://localhost/q";

        Assert.Equal(expected, Urls.RedactAddress(input));
        Assert.Equal(expected, Urls.RedactUrlAddress(input));
        Assert.Equal(expected, Urls.RedactValue(input));
        Assert.DoesNotContain("PASS", Urls.RedactText(input));
    }

    [Fact]
    public void Redaction_PrivateUsePathCharactersUseFallbackMarkersWithoutLeakingUserInfo()
    {
        var pathPad = string.Concat(Enumerable.Range(0xE000, 0x1900).Select(i => (char)i));
        var input = "https://127.0.0.1/" + pathPad + " https://user:PASS@localhost/q";

        var structured = Urls.RedactUrlAddress(input);

        Assert.DoesNotContain("PASS", structured);
        Assert.Contains("https://localhost/q", structured);
        Assert.DoesNotContain("PASS", Urls.RedactValue(input));
        Assert.DoesNotContain("PASS", Urls.RedactText(input));
    }

    [Fact]
    public void Redaction_ExhaustedPrivateUseScalarsPreservePathDataAndDistinctAddresses()
    {
        var pad = new StringBuilder();
        for (var value = 0xE000; value <= 0xF8FF; value++)
        {
            pad.Append((char)value);
        }

        for (var value = 0; value < 64; value++)
        {
            pad.Append(char.ConvertFromUtf32(0xF0000 + 1024 * value));
        }

        var path = pad.ToString();
        const string baseUrl = "https://127.0.0.1/";
        var cases = new (string Input, string Expected)[]
        {
            (
                baseUrl + path + "/../lib@v1/index.json next",
                baseUrl + "lib@v1/index.json%20next"
            ),
            (
                baseUrl + path + "/../lib:12@v1.net/index.json next",
                baseUrl + "lib:12@v1.net/index.json%20next"
            ),
            (
                baseUrl + path + "/../x%20http://lib:12@v1.net/path next",
                baseUrl + "x%20http://*c63ec8b2409dc67b@v1.net/path%20next"
            ),
            (
                baseUrl + path + "/../lib@v1/index.json\tnext",
                baseUrl + "lib@v1/index.json%09next"
            ),
        };

        foreach (var (input, expected) in cases)
        {
            Assert.Equal(expected, Urls.RedactAddress(input));
            Assert.Equal(expected, Urls.RedactUrlAddress(input));
            Assert.Equal(expected, Urls.RedactValue(input));
            Assert.Equal(expected, Urls.Redact(new Uri(input)));
        }

        Assert.NotEqual(
            Urls.RedactAddress(baseUrl + path + "/../lib@v1/index.json next"),
            Urls.RedactAddress(baseUrl + "v1/index.json next")
        );
        Assert.Equal(
            baseUrl + "v1/index.json%20next",
            Urls.RedactAddress(baseUrl + "v1/index.json next")
        );
    }

    [Fact]
    public void Redaction_FullyExhaustedPrivateUseScalarsStillPreservePathData()
    {
        var pad = new StringBuilder();
        for (var value = 0xE000; value <= 0xF8FF; value++)
        {
            pad.Append((char)value);
        }

        for (var value = 0xF0000; value <= 0xFFFFD; value++)
        {
            pad.Append(char.ConvertFromUtf32(value));
        }

        var input = "https://127.0.0.1/" + pad + "/../lib@v1/index.json next";

        var redacted = Urls.RedactAddress(input);

        Assert.EndsWith("lib@v1/index.json%20next", redacted);
        Assert.DoesNotContain("PASS", redacted);
    }

    [Fact]
    public void Redaction_PreservesDistinctReachableDriveRelativeLocalPaths()
    {
        const string first = "C:first/a@v1/index.json";
        const string second = "C:second/a@v1/index.json";

        Assert.Equal(first, Urls.RedactAddress(first));
        Assert.Equal(second, Urls.RedactAddress(second));
        Assert.Equal(first, Urls.RedactValue(first));
        Assert.Equal(second, Urls.RedactValue(second));
        Assert.Equal(first, Urls.RedactText(first));
        Assert.Equal(second, Urls.RedactText(second));
        Assert.NotEqual(Urls.RedactAddress(first), Urls.RedactAddress(second));
        Assert.NotEqual(Urls.RedactValue(first), Urls.RedactValue(second));
        Assert.NotEqual(Urls.RedactText(first), Urls.RedactText(second));
    }

    [Theory]
    [InlineData(
        "C:first/a@v1/index.json # https://user:PASS@x/a",
        "C:first/a@v1/index.json # https://x/a"
    )]
    [InlineData("C:file # https://user:PASS@x/a", "C:file # https://x/a")]
    [InlineData(
        "C:first/a@v1/index.json //ACCESSKEY@intranet/a",
        "C:first/a@v1/index.json //intranet/a"
    )]
    [InlineData(
        "C:log#tag,https://user:PASS@host/a",
        "C:log#tag,https://host/a"
    )]
    [InlineData(
        "C:log#tag;https://user:PASS@host/a",
        "C:log#tag;https://host/a"
    )]
    [InlineData(
        "C:log#tag(https://user:PASS@host/a)",
        "C:log#tag(https://host/a)"
    )]
    [InlineData(
        "C:log#tag\"https://user:PASS@host/a\"",
        "C:log#tag\"https://host/a\""
    )]
    [InlineData(
        "C:first/a@v1#tag,https://user:PASS@host/a?key=SECRET",
        "C:first/a@v1#tag,https://host/a"
    )]
    [InlineData(
        "C:log/a@b#tag;//ACCESSKEY@x/a",
        "C:log/a@b#tag;//x/a"
    )]
    [InlineData(
        "C:file # u:PASS@x/a",
        "C:file # u:*2f9acb02faa121bb@x/a"
    )]
    public void Redaction_RedactsIndependentAddressesAfterDriveRelativePath(
        string input,
        string expected
    )
    {
        var address = Urls.RedactAddress(input);
        var urlAddress = Urls.RedactUrlAddress(input);
        var value = Urls.RedactValue(input);
        var text = Urls.RedactText(input);
        Assert.Equal(expected, address);
        Assert.Equal(expected, urlAddress);
        Assert.Equal(expected, value);
        Assert.Equal(expected, text);
        var outputs = string.Join("\n", address, urlAddress, value, text);
        Assert.DoesNotContain("PASS", outputs);
        Assert.DoesNotContain("ACCESSKEY", outputs);
        Assert.DoesNotContain("SECRET", outputs);
    }

    [Fact]
    public void Redaction_RepeatedSeparatorsInDriveRelativePathStayLinear()
    {
        var input =
            "C:docs/a@v1"
            + string.Concat(Enumerable.Repeat(",item", 16000))
            + "/index.json";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = Urls.RedactAddress(input);

        watch.Stop();
        Assert.Equal(input, result);
        Assert.True(
            watch.Elapsed < TimeSpan.FromMilliseconds(500),
            $"elapsed {watch.Elapsed.TotalMilliseconds:F1} ms"
        );
    }

    [Theory]
    [InlineData("https://127.0.0.1/p q:a@v/r?key=SECRET", "https://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r")]
    [InlineData("https://127.0.0.1/p v/r", "https://127.0.0.1/p%20v/r")]
    [InlineData("https://127.0.0.1/p%20q:a@v/r?key=SECRET", "https://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r")]
    [InlineData("https://127.0.0.1/p /q:a@v/r?key=SECRET", "https://127.0.0.1/p%20/*eb6e41176731c9ae@v/r")]
    [InlineData("https://127.0.0.1/p /v/r", "https://127.0.0.1/p%20/v/r")]
    [InlineData("https://127.0.0.1/p%20/q:a@v/r?key=SECRET", "https://127.0.0.1/p%20/*eb6e41176731c9ae@v/r")]
    public void Redaction_PreservesDistinctQaPathDisplaysAndRawEncodedParity(
        string input,
        string expected
    )
    {
        var address = Urls.RedactAddress(input);
        var urlAddress = Urls.RedactUrlAddress(input);
        var value = Urls.RedactValue(input);
        Assert.Equal(expected, address);
        Assert.Equal(expected, urlAddress);
        Assert.Equal(expected, value);
        Assert.DoesNotContain(
            "SECRET",
            string.Join("\n", address, urlAddress, value)
        );
    }

    [Fact]
    public void Redaction_FirstSegmentDriveRelativeIdentityAndHashDirectoriesRemainDistinct()
    {
        const string first = "C:first@v1/index.json";
        const string second = "C:second@v1/index.json";
        const string firstRedacted = "C:*a7937b64b8caa58f@v1/index.json";
        const string secondRedacted = "C:*16367aacb67a4a01@v1/index.json";

        Assert.Equal(firstRedacted, Urls.RedactAddress(first));
        Assert.Equal(secondRedacted, Urls.RedactAddress(second));
        Assert.Equal(firstRedacted, Urls.RedactValue(first));
        Assert.Equal(secondRedacted, Urls.RedactValue(second));
        Assert.Equal(firstRedacted, Urls.RedactText(first));
        Assert.Equal(secondRedacted, Urls.RedactText(second));
        Assert.NotEqual(Urls.RedactAddress(first), Urls.RedactAddress(second));

        const string hashDirectory = "C:pkg@v1/a b#prod/index.json";
        const string plainDirectory = "C:pkg@v1/a b/index.json";
        Assert.Equal("C:*e0ce1a7f3f76d7bf@v1/a b#prod/index.json", Urls.RedactAddress(hashDirectory));
        Assert.Equal("C:*e0ce1a7f3f76d7bf@v1/a b/index.json", Urls.RedactAddress(plainDirectory));
        Assert.NotEqual(
            Urls.RedactAddress(hashDirectory),
            Urls.RedactAddress(plainDirectory)
        );
        Assert.Equal("C:*e0ce1a7f3f76d7bf@v1/a b#*6754af9632a2745e", Urls.RedactAddress("C:pkg@v1/a b#prod"));
        Assert.Equal("C:*e0ce1a7f3f76d7bf@v1/a b", Urls.RedactAddress("C:pkg@v1/a b"));
    }

    [Fact]
    public void Redaction_StripsIndependentAddressCredentialsWithoutStableIdentifier()
    {
        const string first = "https://127.0.0.1/p https://user:!--_@intranet/a";
        const string second = "https://127.0.0.1/p https://user:!$@intranet/a";
        const string expected = "https://127.0.0.1/p%20https://intranet/a";

        Assert.Equal(expected, Urls.RedactAddress(first));
        Assert.Equal(expected, Urls.RedactUrlAddress(first));
        Assert.Equal(expected, Urls.RedactValue(first));
        Assert.Equal(expected, Urls.RedactAddress(second));
        Assert.Equal(expected, Urls.RedactUrlAddress(second));
        Assert.Equal(expected, Urls.RedactValue(second));

        var text = Urls.RedactText(first);
        Assert.Equal("https://127.0.0.1/p https://intranet/a", text);
        Assert.DoesNotContain("!--_", text);
        Assert.DoesNotContain("*", text);
    }

    [Theory]
    [InlineData(
        "https://127.0.0.1/p https://user:!--_@intranet/a",
        "https://127.0.0.1/p%20https://intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/p%20https://user:!--_@intranet/a",
        "https://127.0.0.1/p%20https://intranet/a"
    )]
    [InlineData(
        "https://127.0.0.1/p /q:!$@v/r",
        "https://127.0.0.1/p%20/*361b60c62d02878c@v/r"
    )]
    [InlineData(
        "https://127.0.0.1/p%20/q:!$@v/r",
        "https://127.0.0.1/p%20/*361b60c62d02878c@v/r"
    )]
    public void Redaction_SymbolPasswordsAreFullyMaskedAcrossModes(string input, string expected)
    {
        var address = Urls.RedactAddress(input);
        var urlAddress = Urls.RedactUrlAddress(input);
        var value = Urls.RedactValue(input);
        var text = Urls.RedactText(input);
        Assert.Equal(expected, address);
        Assert.Equal(expected, urlAddress);
        Assert.Equal(expected, value);
        var outputs = string.Join("\n", address, urlAddress, value, text);
        Assert.DoesNotContain("!--_", outputs);
        Assert.DoesNotContain("!$", outputs);
        Assert.DoesNotContain("PASS", outputs);
    }

    [Theory]
    [InlineData(
        "https://127.0.0.1/p q:a@v/r?key=SECRET",
        "https://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r",
        "https://127.0.0.1/p q:*ca978112ca1bbdca@v/r"
    )]
    [InlineData(
        "https://127.0.0.1/p q:b@v/r?key=SECRET",
        "https://127.0.0.1/p%20q:*3e23e8160039594a@v/r",
        "https://127.0.0.1/p q:*3e23e8160039594a@v/r"
    )]
    [InlineData(
        "https://127.0.0.1/p q:c@v/r?key=SECRET",
        "https://127.0.0.1/p%20q:*2e7d2c03a9507ae2@v/r",
        "https://127.0.0.1/p q:*2e7d2c03a9507ae2@v/r"
    )]
    [InlineData(
        "https://127.0.0.1/p%20q:a@v/r?key=SECRET",
        "https://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r",
        "https://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r"
    )]
    [InlineData(
        "https://127.0.0.1/p /q:a@v/r?key=SECRET",
        "https://127.0.0.1/p%20/*eb6e41176731c9ae@v/r",
        "https://127.0.0.1/p /*eb6e41176731c9ae@v/r"
    )]
    [InlineData(
        "https://127.0.0.1/p /q:b@v/r?key=SECRET",
        "https://127.0.0.1/p%20/*4fbde1ef38776b63@v/r",
        "https://127.0.0.1/p /*4fbde1ef38776b63@v/r"
    )]
    [InlineData(
        "https://127.0.0.1/p /q:c@v/r?key=SECRET",
        "https://127.0.0.1/p%20/*9c8d3232d7f722a3@v/r",
        "https://127.0.0.1/p /*9c8d3232d7f722a3@v/r"
    )]
    public void Redaction_EqualLengthHttpPathDataRemainsDistinctAcrossModes(
        string input,
        string structuredExpected,
        string textExpected
    )
    {
        Assert.Equal(structuredExpected, Urls.RedactAddress(input));
        Assert.Equal(structuredExpected, Urls.RedactUrlAddress(input));
        Assert.Equal(structuredExpected, Urls.RedactValue(input));
        Assert.Equal(textExpected, Urls.RedactText(input));
    }

    [Theory]
    [InlineData(
        "https://127.0.0.1/p http://lib:12@v1.net/path",
        "https://127.0.0.1/p%20http://*c63ec8b2409dc67b@v1.net/path",
        "https://127.0.0.1/p http://v1.net/path"
    )]
    [InlineData(
        "https://127.0.0.1/p http://lib:34@v1.net/path",
        "https://127.0.0.1/p%20http://*425c759418b52e89@v1.net/path",
        "https://127.0.0.1/p http://v1.net/path"
    )]
    [InlineData(
        "https://127.0.0.1/p%20http://lib:12@v1.net/path",
        "https://127.0.0.1/p%20http://*c63ec8b2409dc67b@v1.net/path",
        "https://127.0.0.1/p%20http://*c63ec8b2409dc67b@v1.net/path"
    )]
    [InlineData(
        "https://127.0.0.1/p%20http://lib:34@v1.net/path",
        "https://127.0.0.1/p%20http://*425c759418b52e89@v1.net/path",
        "https://127.0.0.1/p%20http://*425c759418b52e89@v1.net/path"
    )]
    [InlineData(
        "https://127.0.0.1/p http://pkg:v1@v1.net/path",
        "https://127.0.0.1/p%20http://*606d737e0ed26dae@v1.net/path",
        "https://127.0.0.1/p http://v1.net/path"
    )]
    [InlineData(
        "https://127.0.0.1/p http://pkg:v2@v1.net/path",
        "https://127.0.0.1/p%20http://*933ec1c2da2de8a2@v1.net/path",
        "https://127.0.0.1/p http://v1.net/path"
    )]
    [InlineData(
        "https://127.0.0.1/p%20http://pkg:v1@v1.net/path",
        "https://127.0.0.1/p%20http://*606d737e0ed26dae@v1.net/path",
        "https://127.0.0.1/p%20http://*606d737e0ed26dae@v1.net/path"
    )]
    [InlineData(
        "https://127.0.0.1/p%20http://pkg:v2@v1.net/path",
        "https://127.0.0.1/p%20http://*933ec1c2da2de8a2@v1.net/path",
        "https://127.0.0.1/p%20http://*933ec1c2da2de8a2@v1.net/path"
    )]
    [InlineData(
        "https://127.0.0.1/p%20http://pkg:alpha@v1.net/path",
        "https://127.0.0.1/p%20http://*f0b7cdc00587e8b6@v1.net/path",
        "https://127.0.0.1/p%20http://*f0b7cdc00587e8b6@v1.net/path"
    )]
    public void Redaction_EmbeddedAddressVersionStructuredDisplayIgnoresWhitespaceSpelling(
        string input,
        string structuredExpected,
        string textExpected
    )
    {
        Assert.Equal(structuredExpected, Urls.RedactAddress(input));
        Assert.Equal(structuredExpected, Urls.RedactUrlAddress(input));
        Assert.Equal(structuredExpected, Urls.RedactValue(input));
        Assert.Equal(structuredExpected, Urls.Redact(new Uri(input)));
        // Free text splits at literal whitespace and redacts the tail as its own
        // address; structured fields keep the containing URI's path identity.
        Assert.Equal(textExpected, Urls.RedactText(input));
        Assert.DoesNotContain("lib", structuredExpected);
        Assert.DoesNotContain("lib", textExpected);
    }

    [Fact]
    public void Redaction_HttpPathDataVariantsStayDistinctIncludingEmbeddedAuthorityShapes()
    {
        var qa = Urls.RedactAddress("https://127.0.0.1/p q:a@v/r?key=SECRET");
        var qb = Urls.RedactAddress("https://127.0.0.1/p q:b@v/r?key=SECRET");
        var qc = Urls.RedactAddress("https://127.0.0.1/p q:c@v/r?key=SECRET");
        Assert.NotEqual(qa, qb);
        Assert.NotEqual(qa, qc);
        Assert.NotEqual(qb, qc);

        var embedded12 = Urls.RedactAddress(
            "https://127.0.0.1/p%20http://lib:12@v1.net/path"
        );
        var embedded34 = Urls.RedactAddress(
            "https://127.0.0.1/p%20http://lib:34@v1.net/path"
        );
        Assert.Equal(
            "https://127.0.0.1/p%20http://*c63ec8b2409dc67b@v1.net/path",
            embedded12
        );
        Assert.Equal(
            "https://127.0.0.1/p%20http://*425c759418b52e89@v1.net/path",
            embedded34
        );
        Assert.NotEqual(embedded12, embedded34);
        var v1 = Urls.RedactAddress("https://127.0.0.1/p http://pkg:v1@v1.net/path");
        var v2 = Urls.RedactAddress("https://127.0.0.1/p http://pkg:v2@v1.net/path");
        var alpha = Urls.RedactAddress("https://127.0.0.1/p http://pkg:alpha@v1.net/path");
        Assert.Equal(
            "https://127.0.0.1/p%20http://*606d737e0ed26dae@v1.net/path",
            v1
        );
        Assert.Equal(
            "https://127.0.0.1/p%20http://*933ec1c2da2de8a2@v1.net/path",
            v2
        );
        Assert.Equal(
            "https://127.0.0.1/p%20http://*f0b7cdc00587e8b6@v1.net/path",
            alpha
        );
        Assert.Equal(v1, Urls.RedactAddress("https://127.0.0.1/p%20http://pkg:v1@v1.net/path"));
        Assert.Equal(v2, Urls.RedactAddress("https://127.0.0.1/p%20http://pkg:v2@v1.net/path"));
        Assert.NotEqual(
            Urls.RedactUrlAddress("https://127.0.0.1/p%20http://pkg:v1@v1.net/path"),
            Urls.RedactUrlAddress("https://127.0.0.1/p%20http://pkg:v2@v1.net/path")
        );
        Assert.NotEqual(v1, v2);
        Assert.NotEqual(v1, alpha);
        Assert.NotEqual(v2, alpha);
        Assert.Equal(
            "https://127.0.0.1/p%20http://*c63ec8b2409dc67b@v1.net/path",
            Urls.RedactAddress("https://127.0.0.1/p http://lib:12@v1.net/path")
        );
        Assert.Equal(
            "https://127.0.0.1/p%20http://*425c759418b52e89@v1.net/path",
            Urls.RedactAddress("https://127.0.0.1/p http://lib:34@v1.net/path")
        );
        Assert.Equal(
            embedded12,
            Urls.RedactAddress("https://127.0.0.1/p http://lib:12@v1.net/path")
        );
        Assert.Equal(
            embedded34,
            Urls.RedactAddress("https://127.0.0.1/p http://lib:34@v1.net/path")
        );
    }

    [Theory]
    [InlineData("pkg:v", "pkg:x", "*d5e0d51d40e1bfa4", "*8e9241c0b298d93f")]
    [InlineData("pkg:RELEASE", "pkg:RC", "*2b85496915275b2b", "*51562dd8d1725742")]
    [InlineData("pkg:版本", "pkg:新版", "*d86342fb76d5f91d", "*d894df2282081dbb")]
    [InlineData("pkg:rc!a", "pkg:rc!b", "*6ac34a2be09be216", "*b89184fe04e35bbc")]
    [InlineData("pkg:++", "pkg:--", "*3ed64ee2a2a01981", "*ff5dac012bf14d26")]
    [InlineData("pkg:!", "pkg:~", "*731f575bdabc9c5e", "*b639b908b30dfac7")]
    [InlineData("pkg:...", "pkg:___", "*9d0186e146b0f507", "*201a4e6fdaed2fe0")]
    public void Redaction_VersionLabelClassesPreserveDistinctPathIdentity(
        string firstLabel,
        string secondLabel,
        string firstHash,
        string secondHash
    )
    {
        var firstExpected = $"https://127.0.0.1/p%20http://{firstHash}@v1.net/path";
        var secondExpected = $"https://127.0.0.1/p%20http://{secondHash}@v1.net/path";

        foreach (var boundary in new[] { " ", "%20" })
        {
            var first = $"https://127.0.0.1/p{boundary}http://{firstLabel}@v1.net/path";
            var second = $"https://127.0.0.1/p{boundary}http://{secondLabel}@v1.net/path";

            Assert.Equal(firstExpected, Urls.RedactAddress(first));
            Assert.Equal(firstExpected, Urls.RedactUrlAddress(first));
            Assert.Equal(firstExpected, Urls.RedactValue(first));
            Assert.Equal(firstExpected, Urls.Redact(new Uri(first)));
            Assert.Equal(secondExpected, Urls.RedactAddress(second));
            Assert.Equal(secondExpected, Urls.RedactUrlAddress(second));
            Assert.Equal(secondExpected, Urls.RedactValue(second));
            Assert.Equal(secondExpected, Urls.Redact(new Uri(second)));
            Assert.NotEqual(Urls.RedactAddress(first), Urls.RedactAddress(second));
            Assert.NotEqual(Urls.RedactUrlAddress(first), Urls.RedactUrlAddress(second));
            Assert.NotEqual(Urls.RedactValue(first), Urls.RedactValue(second));
            Assert.NotEqual(Urls.Redact(new Uri(first)), Urls.Redact(new Uri(second)));
        }
    }

    [Theory]
    [InlineData("pkg:v", "pkg:x", "*d5e0d51d40e1bfa4", "*8e9241c0b298d93f")]
    [InlineData("pkg:RELEASE", "pkg:RC", "*2b85496915275b2b", "*51562dd8d1725742")]
    [InlineData("pkg:+-", "pkg:-+", "*6c08ff21d01cab59", "*602d58f5077d409e")]
    [InlineData("pkg:rc!a", "pkg:rc!b", "*6ac34a2be09be216", "*b89184fe04e35bbc")]
    [InlineData("pkg:Va", "pkg:Xb", "*f0758549628df49a", "*922611a55fda561f")]
    [InlineData("pkg:++", "pkg:--", "*3ed64ee2a2a01981", "*ff5dac012bf14d26")]
    [InlineData("pkg:!", "pkg:~", "*731f575bdabc9c5e", "*b639b908b30dfac7")]
    [InlineData("pkg:...", "pkg:___", "*9d0186e146b0f507", "*201a4e6fdaed2fe0")]
    public void Redaction_PathIdentityIndependentOfEmbeddedAuthorityHost(
        string firstLabel,
        string secondLabel,
        string firstHash,
        string secondHash
    )
    {
        foreach (
            var host in new[]
            {
                "v1.net",
                "internal",
                "localhost",
                "127.0.0.1",
                "[::1]:8080",
                "v1.net.",
                "v1.net.:8080",
            }
        )
        {
            foreach (var boundary in new[] { " ", "%20" })
            {
                var first =
                    $"https://127.0.0.1/p{boundary}http://{firstLabel}@{host}/path";
                var second =
                    $"https://127.0.0.1/p{boundary}http://{secondLabel}@{host}/path";
                var firstExpected =
                    $"https://127.0.0.1/p%20http://{firstHash}@{host}/path";
                var secondExpected =
                    $"https://127.0.0.1/p%20http://{secondHash}@{host}/path";

                Assert.Equal(firstExpected, Urls.RedactAddress(first));
                Assert.Equal(firstExpected, Urls.RedactUrlAddress(first));
                Assert.Equal(firstExpected, Urls.RedactValue(first));
                Assert.Equal(firstExpected, Urls.Redact(new Uri(first)));
                Assert.Equal(secondExpected, Urls.RedactAddress(second));
                Assert.Equal(secondExpected, Urls.RedactUrlAddress(second));
                Assert.Equal(secondExpected, Urls.RedactValue(second));
                Assert.Equal(secondExpected, Urls.Redact(new Uri(second)));
                Assert.NotEqual(Urls.RedactAddress(first), Urls.RedactAddress(second));
                Assert.NotEqual(
                    Urls.RedactUrlAddress(first),
                    Urls.RedactUrlAddress(second)
                );
                Assert.NotEqual(Urls.RedactValue(first), Urls.RedactValue(second));
                Assert.NotEqual(
                    Urls.Redact(new Uri(first)),
                    Urls.Redact(new Uri(second))
                );
            }
        }
    }

    [Fact]
    public void Redaction_PathIdentityDistinguishesUnicodeAuthorityPaths()
    {
        const string first =
            "https://127.0.0.1/p%20http://pkg:v@例子.测试/path";
        const string second =
            "https://127.0.0.1/p%20http://pkg:x@例子.测试/path";

        Assert.NotEqual(Urls.RedactAddress(first), Urls.RedactAddress(second));
        Assert.NotEqual(Urls.RedactUrlAddress(first), Urls.RedactUrlAddress(second));
        Assert.NotEqual(Urls.RedactValue(first), Urls.RedactValue(second));
        Assert.NotEqual(Urls.Redact(new Uri(first)), Urls.Redact(new Uri(second)));
        Assert.Equal(Urls.RedactAddress(first), Urls.RedactAddress(first));
        Assert.Equal(Urls.RedactAddress(second), Urls.RedactAddress(second));
    }

    [Theory]
    [InlineData("pkg:%76", "pkg:v", "*d5e0d51d40e1bfa4")]
    [InlineData("pkg:%78", "pkg:x", "*8e9241c0b298d93f")]
    [InlineData("pkg:%52%45%4C%45%41%53%45", "pkg:RELEASE", "*2b85496915275b2b")]
    [InlineData("pkg:%52%43", "pkg:RC", "*51562dd8d1725742")]
    [InlineData("pkg:%E7%89%88%E6%9C%AC", "pkg:版本", "*d86342fb76d5f91d")]
    [InlineData("pkg:%E6%96%B0%E7%89%88", "pkg:新版", "*d894df2282081dbb")]
    [InlineData("pkg:rc!%61", "pkg:rc!a", "*6ac34a2be09be216")]
    [InlineData("pkg:rc!%62", "pkg:rc!b", "*b89184fe04e35bbc")]
    public void Redaction_PercentEncodedVersionLabelsMatchDecodedIdentity(
        string encodedLabel,
        string literalLabel,
        string hash
    )
    {
        var encoded = $"https://127.0.0.1/p%20http://{encodedLabel}@v1.net/path";
        var literal = $"https://127.0.0.1/p%20http://{literalLabel}@v1.net/path";
        var expected = $"https://127.0.0.1/p%20http://{hash}@v1.net/path";

        Assert.Equal(expected, Urls.RedactAddress(encoded));
        Assert.Equal(expected, Urls.RedactUrlAddress(encoded));
        Assert.Equal(expected, Urls.RedactValue(encoded));
        Assert.Equal(expected, Urls.Redact(new Uri(encoded)));
        Assert.Equal(expected, Urls.RedactAddress(literal));
        Assert.Equal(expected, Urls.RedactUrlAddress(literal));
        Assert.Equal(expected, Urls.RedactValue(literal));
        Assert.Equal(expected, Urls.Redact(new Uri(literal)));
    }

    [Fact]
    public void Redaction_EqualLengthDriveRelativeDirectoriesAndHashFragmentsStayDistinct()
    {
        const string foo = "C:foo@v1/index.json";
        const string bar = "C:bar@v1/index.json";
        const string fooExpected = "C:*2c26b46b68ffc68f@v1/index.json";
        const string barExpected = "C:*fcde2b2edba56bf4@v1/index.json";
        Assert.Equal(fooExpected, Urls.RedactAddress(foo));
        Assert.Equal(barExpected, Urls.RedactAddress(bar));
        Assert.Equal(fooExpected, Urls.RedactValue(foo));
        Assert.Equal(barExpected, Urls.RedactValue(bar));
        Assert.Equal(fooExpected, Urls.RedactText(foo));
        Assert.Equal(barExpected, Urls.RedactText(bar));
        Assert.NotEqual(Urls.RedactAddress(foo), Urls.RedactAddress(bar));

        const string prod = "C:*e0ce1a7f3f76d7bf@v1/a b#*6754af9632a2745e";
        const string test = "C:*e0ce1a7f3f76d7bf@v1/a b#*9f86d081884c7d65";
        Assert.Equal(prod, Urls.RedactAddress("C:pkg@v1/a b#prod"));
        Assert.Equal(test, Urls.RedactAddress("C:pkg@v1/a b#test"));
        Assert.NotEqual(Urls.RedactAddress("C:pkg@v1/a b#prod"), Urls.RedactAddress("C:pkg@v1/a b#test"));
    }

    [Fact]
    public void Redaction_ExhaustedSingleScalarPoolAvoidsMixedEncodedMarkerCollisions()
    {
        var pad = new StringBuilder();
        for (var value = 0xE000; value <= 0xF8FF; value++)
        {
            pad.Append((char)value);
        }

        for (var value = 0xF0000; value <= 0xFFFFD; value++)
        {
            pad.Append(char.ConvertFromUtf32(value));
        }

        var path = pad.ToString();
        const char edge = '\uE000';
        var cases = new (string Input, string Expected)[]
        {
            (
                "https://127.0.0.1/" + path + "/../" + edge + "%EE%80%80/a next",
                "https://127.0.0.1/%EE%80%80%EE%80%80/a%20next"
            ),
            (
                "https://127.0.0.1/" + path + "/../%EE%80%80" + edge + "/a next",
                "https://127.0.0.1/%EE%80%80%EE%80%80/a%20next"
            ),
            (
                "https://127.0.0.1/" + path + "/../" + edge + " " + edge + "/a next",
                "https://127.0.0.1/%EE%80%80%20%EE%80%80/a%20next"
            ),
        };

        foreach (var (input, expected) in cases)
        {
            Assert.Equal(expected, Urls.RedactAddress(input));
            Assert.Equal(expected, Urls.RedactUrlAddress(input));
            Assert.Equal(expected, Urls.RedactValue(input));
            Assert.Equal(expected, Urls.Redact(new Uri(input)));
        }
    }

    [Theory]
    [InlineData("done @KEY=SECRET")]
    [InlineData("done @alice:PASS")]
    [InlineData("done @alice/SECRET")]
    [InlineData("done @SECRET")]
    [InlineData("done @a@SECRET")]
    [InlineData("done @")]
    public void RedactText_QueryAndFragmentTailHideInvalidStructuredSuffixSecrets(string tail)
    {
        foreach (var marker in new[] { "?x=abc ", "#x=abc " })
        {
            var input = "error https://127.0.0.1/a" + marker + tail;
            const string expected = "error https://127.0.0.1/a";
            Assert.Equal(expected, Urls.RedactText(input));
            Assert.Equal(expected, Urls.RedactValue(input));
        }
    }

    [Theory]
    [InlineData("failed @alice")]
    [InlineData("done pkg@v1.2")]
    [InlineData("done USER@EXAMPLE.NET")]
    [InlineData("done alice@localhost")]
    [InlineData("done host:1234")]
    [InlineData("done SeCrEt@foo.bar")]
    [InlineData("done SECRET@foo.bar")]
    public void RedactText_QueryAndFragmentTailPreserveWellFormedStructuredSuffixes(string tail)
    {
        foreach (var marker in new[] { "?x=abc ", "#x=abc " })
        {
            var input = "error https://127.0.0.1/a" + marker + tail;
            var expected = "error https://127.0.0.1/a " + tail;
            Assert.Equal(expected, Urls.RedactText(input));
            Assert.Equal(expected, Urls.RedactValue(input));
        }
    }

    [Theory]
    [InlineData("cannot resolve hostname")]
    [InlineData("unexpected end of stream")]
    [InlineData("access forbidden")]
    [InlineData("operation canceled")]
    [InlineData("too many redirects")]
    [InlineData("malformed response")]
    [InlineData("disk full")]
    [InlineData("Disk Full")]
    [InlineData("DISK FULL")]
    [InlineData("Disk FULL")]
    [InlineData("request entity too large")]
    [InlineData("Request Entity Too Large")]
    [InlineData("No Space Left On Device")]
    [InlineData("NO SPACE LEFT ON DEVICE")]
    [InlineData("Service Temporarily Unavailable")]
    [InlineData("SERVICE TEMPORARILY UNAVAILABLE")]
    [InlineData("Connection refused (10061)")]
    [InlineData("connection refused 10061")]
    [InlineData("Connection refused (ECONNREFUSED)")]
    [InlineData("File not found (0x80070002)")]
    [InlineData("Permission denied (errno 13)")]
    [InlineData("Permission denied (errno=13)")]
    [InlineData("errno=13")]
    [InlineData("errno=ECONNREFUSED")]
    [InlineData("Invalid argument")]
    [InlineData("Operation not permitted (EPERM)")]
    [InlineData("No such file or directory (ENOENT)")]
    [InlineData("Bad file descriptor (EBADF)")]
    [InlineData("Resource temporarily unavailable (EAGAIN)")]
    [InlineData("Broken pipe (errno 32)")]
    [InlineData("Illegal seek (ESPIPE)")]
    [InlineData("Access denied (0x80070005)")]
    [InlineData("Name or service not known (EAI_NONAME)")]
    [InlineData("Invalid argument (EINVAL)")]
    [InlineData("Access denied (HRESULT 0x80070005)")]
    [InlineData("Access denied (HRESULT: 0x80070005)")]
    [InlineData("Network error (NSURLErrorDomain -1009)")]
    [InlineData("Network error (NSURLErrorDomain 1009)")]
    [InlineData("Connection refused (WinError 10061)")]
    [InlineData("Connection refused (WinError -10061)")]
    [InlineData("File error (OSStatus -36)")]
    [InlineData("Access denied (HRESULT=0x80070005)")]
    [InlineData("Access denied (HRESULT:0x80070005)")]
    [InlineData("Network error (NSURLErrorDomain Code=-1009)")]
    [InlineData("network error (NSURLErrorDomain Code: -1009)")]
    [InlineData("Connection refused (WinError=10061)")]
    [InlineData("SSL error (OpenSSL 3.0)")]
    [InlineData("SSL error (OpenSSL 1.1.1)")]
    [InlineData("Permission denied (errno = 13)")]
    [InlineData("Permission denied (errno= 13)")]
    [InlineData("Access denied (HRESULT=-2147024891)")]
    [InlineData("Access denied (HRESULT = 0x80070005)")]
    [InlineData("Network error (NSURLErrorDomain Code = -1009)")]
    [InlineData("Connection refused (WinError = 10061)")]
    [InlineData("Win32 error code 5")]
    [InlineData("Not a directory")]
    [InlineData("Operation not supported")]
    [InlineData("I/O error")]
    [InlineData("HTTP/2 stream closed")]
    [InlineData("HTTP/1.1 503 Service Unavailable")]
    [InlineData("TLSv1.2 handshake failed")]
    [InlineData("磁盘已满，无法写入")]
    [InlineData("磁盘已满,无法写入")]
    [InlineData("read-only file system")]
    [InlineData("Read-only file system")]
    [InlineData("Read-Only File System")]
    [InlineData("service temporarily unavailable")]
    [InlineData("resource busy")]
    [InlineData("no space left on device")]
    [InlineData("磁盘空间不足")]
    public void RedactText_QueryAndFragmentTailPreserveCompositionalDiagnostics(string tail)
    {
        foreach (var marker in new[] { "?x=abc ", "#x=abc " })
        {
            var input = "error https://127.0.0.1/a" + marker + tail;
            var expected = "error https://127.0.0.1/a " + tail;
            Assert.Equal(expected, Urls.RedactText(input));
            Assert.Equal(expected, Urls.RedactValue(input));
        }
    }

    [Theory]
    [InlineData("https://127.0.0.1/p https://user:!--_@intranet/a")]
    [InlineData("https://127.0.0.1/p /q:!$@v/r")]
    [InlineData("https://127.0.0.1/p q:a@v/r")]
    [InlineData("C:foo@v1/index.json")]
    [InlineData("C:pkg@v1/a b#prod")]
    public void Redact_RepeatedDisplayOfSameRawInputRemainsStable(string input)
    {
        var address = Urls.RedactAddress(input);
        var urlAddress = Urls.RedactUrlAddress(input);
        var value = Urls.RedactValue(input);
        var text = Urls.RedactText(input);

        Assert.Equal(address, Urls.RedactAddress(input));
        Assert.Equal(urlAddress, Urls.RedactUrlAddress(input));
        Assert.Equal(value, Urls.RedactValue(input));
        Assert.Equal(text, Urls.RedactText(input));
    }

    [Fact]
    public void SeikoException_WrappingPreservesSinglePassDisplayProvenance()
    {
        const string rawPath = "http://127.0.0.1/p%20q:a@v/r";
        const string once = "http://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r";
        var leaf = new SeikoException($"source 'first': HTTP 404 for {rawPath}", "source");
        Assert.Equal($"source 'first': HTTP 404 for {once}", leaf.Message);
        Assert.Equal($"source 'first': HTTP 404 for {rawPath}", leaf.RawMessage);

        var wrapped = SeikoException.FromParts(
            $"attempt: {SeikoException.RawMessageOf(leaf)}",
            $"attempt: {SeikoException.DisplayMessage(leaf)}",
            "source",
            leaf
        );
        Assert.Equal($"attempt: source 'first': HTTP 404 for {once}", wrapped.Message);
        Assert.Equal($"attempt: source 'first': HTTP 404 for {rawPath}", wrapped.RawMessage);
        Assert.Equal(wrapped.Message, SeikoException.DisplayMessage(wrapped));

        var aggregate = SeikoException.FromParts(
            $"aggregate: {SeikoException.RawMessageOf(wrapped)}",
            $"aggregate: {SeikoException.DisplayMessage(wrapped)}",
            "source"
        );
        Assert.Equal(
            $"aggregate: attempt: source 'first': HTTP 404 for {once}",
            aggregate.Message
        );
        Assert.Equal(
            $"aggregate: attempt: source 'first': HTTP 404 for {rawPath}",
            aggregate.RawMessage
        );
        Assert.NotEqual(aggregate.Message, Urls.RedactValue(aggregate.Message));
    }

    [Fact]
    public void Redact_DisplayedPathDataIsDistinctWhenUsedAsRawLocation()
    {
        const string primary = "http://127.0.0.1/p%20q:a@v/r";
        const string mirror = "http://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r";
        const string primaryDisplay = "http://127.0.0.1/p%20q:*ca978112ca1bbdca@v/r";
        Assert.Equal(primaryDisplay, Urls.RedactAddress(primary));
        Assert.Equal(primaryDisplay, Urls.RedactUrlAddress(primary));
        Assert.Equal(primaryDisplay, Urls.RedactValue(primary));

        var mirrorDisplay = Urls.RedactAddress(mirror);
        Assert.NotEqual(primaryDisplay, mirrorDisplay);
        Assert.NotEqual(mirror, mirrorDisplay);
        Assert.NotEqual(primaryDisplay, Urls.RedactUrlAddress(mirror));
        Assert.NotEqual(primaryDisplay, Urls.RedactValue(mirror));

        const string driveDisplay = "C:*a7937b64b8caa58f@v1/index.json";
        Assert.Equal(driveDisplay, Urls.RedactAddress("C:first@v1/index.json"));
        Assert.NotEqual(driveDisplay, Urls.RedactAddress(driveDisplay));

        const string localDisplay = "C:*e0ce1a7f3f76d7bf@v1/a b#*6754af9632a2745e";
        Assert.Equal(localDisplay, Urls.RedactAddress("C:pkg@v1/a b#prod"));
        Assert.NotEqual(localDisplay, Urls.RedactAddress(localDisplay));

        var pathDisplay = Urls.RedactAddress("https://127.0.0.1/p /q:!$@v/r");
        Assert.NotEqual(pathDisplay, Urls.RedactAddress(pathDisplay));
    }

    [Theory]
    [InlineData(
        "source 'C:first/a@v1#tag,https://user:PASS@host/a?key=SECRET' not found",
        "source 'C:first/a@v1#tag,https://host/a' not found"
    )]
    [InlineData(
        "source 'C:log/a@b#tag;//ACCESSKEY@x/a' not found",
        "source 'C:log/a@b#tag;//x/a' not found"
    )]
    [InlineData(
        "source 'C:file # u:PASS@x/a' not found",
        "source 'C:file # u:*2f9acb02faa121bb@x/a' not found"
    )]
    public void RedactText_RedactsDriveRelativeAuditErrorsWithoutCorruptingQuotes(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
        Assert.Equal(expected, Urls.RedactValue(input));
    }
}
