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

        Assert.Equal(
            "source 'x' index http://example.invalid/a.json done",
            result
        );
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
        "error https://127.0.0.1/my%20folder/pkg@v1/index.json done"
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

    public static TheoryData<string, string> StructuredAddressRedactions => new()
    {
        {
            "https://127.0.0.1/a?sig=FIRST SECRETTAIL https://127.0.0.1/b",
            "https://127.0.0.1/a"
        },
        {
            "https://127.0.0.1/a?x=A SECRETTAIL foo:bar@baz",
            "https://127.0.0.1/a"
        },
        {
            "https://127.0.0.1/a?token=FIRST SECRETTAIL",
            "https://127.0.0.1/a"
        },
        {
            "https://127.0.0.1/a?sig=FIRST'SECRET",
            "https://127.0.0.1/a"
        },
        {
            "https://127.0.0.1/p q:a@v/r?key=SECRET",
            "https://127.0.0.1/p%20q:a@v/r"
        },
        {
            "https://127.0.0.1/p /q:a@v/r?key=SECRET",
            "https://127.0.0.1/p%20/q:a@v/r"
        },
        {
            "https://127.0.0.1/my folder/pkg@v1/index.json?token=FIRST SECRETTAIL",
            "https://127.0.0.1/my%20folder/pkg@v1/index.json"
        },
        {
            "http://user:PASS WORD@127.0.0.1/a?sig=SEC",
            "http://127.0.0.1/a"
        },
        {
            "user:PASS WORD@127.0.0.1/a?sig=SEC",
            "127.0.0.1/a"
        },
        {
            "//user:PASS WORD@127.0.0.1/a?sig=SEC",
            "//127.0.0.1/a"
        },
        {
            "https:/user:PASS WORD@127.0.0.1/a?sig=SEC",
            "https:/127.0.0.1/a"
        },
        {
            "https:/user:PASS/PART/WORD@127.0.0.1/a?sig=SEC",
            "https:/127.0.0.1/a"
        },
        {
            "https:/user:PASS/a:b/c@127.0.0.1/q",
            "https:/127.0.0.1/q"
        },
        {
            "https:/user:PASS/a:b/@127.0.0.1/q",
            "https:/127.0.0.1/q"
        },
        {
            "https://127.0.0.1/p@a /q:a@v/r?key=SECRET",
            "https://127.0.0.1/p@a%20/q:a@v/r"
        },
        {
            "https:/user:PASS?extra@127.0.0.1/a",
            "https:/127.0.0.1/a"
        },
        {
            "user:PASS#WORD@127.0.0.1/a",
            "127.0.0.1/a"
        },
        {
            "/prefix/user:PASS/a/b@127.0.0.1/path?sig=SEC",
            "/prefix/127.0.0.1/path"
        },
        {
            "/user:PASS/WORD@127.0.0.1/a",
            "/127.0.0.1/a"
        },
        {
            "C:/user:PASS/a/b@127.0.0.1/path?sig=SEC",
            "C:/127.0.0.1/path"
        },
        {
            "https://127.0.0.1/a https://127.0.0.1/b",
            "https://127.0.0.1/a%20https://127.0.0.1/b"
        },
        { "\\\\user:PASS@127.0.0.1\\a?sig=SECRET", "\\\\127.0.0.1\\a" },
        { "u:PASS@127.0.0.1/a", "127.0.0.1/a" },
        {
            "https://127.0.0.1/a https://user:PASS@127.0.0.1/b",
            "https://127.0.0.1/a%20https://127.0.0.1/b"
        },
        {
            "https:/ACCESSKEY@127.0.0.1/a?sig=SECRET",
            "https:/127.0.0.1/a"
        },
        { "//ACCESSKEY@127.0.0.1/a", "//127.0.0.1/a" },
        {
            "https:/user:PASS@WORD@127.0.0.1/a?sig=SECRET",
            "https:/127.0.0.1/a"
        },
        { "U:PASS@127.0.0.1/path", "127.0.0.1/path" },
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
        {
            "https://127.0.0.1/a failed b/c?sig=SECRET",
            "https://127.0.0.1/a%20failed%20b/c"
        },
        {
            "https:/user:PASS failed WORD@127.0.0.1/x",
            "https:/127.0.0.1/x"
        },
        {
            "https://127.0.0.1/p 123 a?sig=SECRET",
            "https://127.0.0.1/p%20123%20a"
        },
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
    [MemberData(nameof(StructuredAddressRedactions))]
    public void RedactValue_RedactsStructuredHttpAddress(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactValue(input));
    }

    [Theory]
    [MemberData(nameof(StructuredAddressRedactions))]
    public void RedactText_RedactsStructuredHttpAddress(string input, string expected)
    {
        Assert.Equal(expected, Urls.RedactText(input));
    }

    [Theory]
    [InlineData(
        "error https://127.0.0.1/a?token=FIRST SECRETTAIL",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?sig=FIRST SECRETTAIL https://127.0.0.1/b",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error 'https://127.0.0.1/a?sig=FIRST'SECRET'",
        "error 'https://127.0.0.1/a'"
    )]
    [InlineData(
        "failed user:PASS WORD@127.0.0.1/a?sig=SEC",
        "failed 127.0.0.1/a"
    )]
    [InlineData(
        "failed //user:PASS WORD@127.0.0.1/a?sig=SEC",
        "failed //127.0.0.1/a"
    )]
    [InlineData(
        "failed 'https:/user:PASS/a:b/c@127.0.0.1/q'",
        "failed 'https:/127.0.0.1/q'"
    )]
    [InlineData(
        "error https://127.0.0.1/a?sig=FIRST; SECRETTAIL",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?sig=FIRST, SECRETTAIL",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error 'https://127.0.0.1/a?sig=FIRST' SECRETTAIL'",
        "error 'https://127.0.0.1/a'"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=FIRST^SECRETTAIL",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "failed user:PASS WORD THREE@127.0.0.1/a?sig=SEC",
        "failed 127.0.0.1/a"
    )]
    [InlineData(
        "failed //user:PASS WORD THREE@127.0.0.1/a?sig=SEC",
        "failed //127.0.0.1/a"
    )]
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
    [InlineData(
        "error user:PASS @127.0.0.1/a",
        "error 127.0.0.1/a"
    )]
    [InlineData(
        "error https:/user:PASS WORD THREE@127.0.0.1/q",
        "error https:/127.0.0.1/q"
    )]
    [InlineData(
        "error https://127.0.0.1/a?sig=FIRST; secret123",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?token=xx lowercase123",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?token=xx lowercase",
        "error https://127.0.0.1/a lowercase"
    )]
    [InlineData(
        "error https://127.0.0.1/a?token=xx Failed to open",
        "error https://127.0.0.1/a Failed to open"
    )]
    [InlineData(
        "error https://127.0.0.1/a b c/d?sig=SECRET",
        "error https://127.0.0.1/a%20b%20c/d"
    )]
    [InlineData(
        "error 'https://127.0.0.1/a?sig=FIRST' WORD SECRETTAIL'",
        "error 'https://127.0.0.1/a'"
    )]
    [InlineData(
        "error https://127.0.0.1/a https://user:PASS@127.0.0.1/b",
        "error https://127.0.0.1/a%20https://127.0.0.1/b"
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
    [InlineData(
        "error https://127.0.0.1/a?token=xx secret done",
        "error https://127.0.0.1/a secret done"
    )]
    [InlineData(
        "error https://127.0.0.1/a?token=xx secret tail",
        "error https://127.0.0.1/a secret tail"
    )]
    [InlineData(
        "error https://127.0.0.1/a?token=123 SECRET",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?sig=first moreSecret",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?token=abc 123456",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc request timed out",
        "error https://127.0.0.1/a request timed out"
    )]
    [InlineData(
        "error https://127.0.0.1/a?sig=abc connection lost",
        "error https://127.0.0.1/a connection lost"
    )]
    [InlineData(
        "error https://127.0.0.1/a missing file",
        "error https://127.0.0.1/a missing file"
    )]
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
        "error https://127.0.0.1/a error 127.0.0.1"
    )]
    [InlineData(
        "error https://127.0.0.1/a?token=xx Failed to open",
        "error https://127.0.0.1/a Failed to open"
    )]
    [InlineData(
        "error https://127.0.0.1/a beta.v1 c/d?sig=SECRET",
        "error https://127.0.0.1/a%20beta.v1%20c/d"
    )]
    [InlineData(
        "error https:/user:PASS a.b word@127.0.0.1/x",
        "error https:/127.0.0.1/x"
    )]
    [InlineData(
        "error https://user:PASS a.b word@127.0.0.1/x",
        "error https://127.0.0.1/x"
    )]
    [InlineData(
        "error https://127.0.0.1/a?token=123; SECRET",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?key=abc done",
        "error https://127.0.0.1/a done"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc HTTP 503",
        "error https://127.0.0.1/a HTTP 503"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc status: timeout",
        "error https://127.0.0.1/a status: timeout"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc done now",
        "error https://127.0.0.1/a done now"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc done.",
        "error https://127.0.0.1/a done."
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc DONE",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error https://127.0.0.1/a?sig=first HTTP 404",
        "error https://127.0.0.1/a HTTP 404"
    )]
    [InlineData(
        "error https://127.0.0.1/a?token=abc Failed to open",
        "error https://127.0.0.1/a Failed to open"
    )]
    [InlineData(
        "error https://127.0.0.1/a?x=abc 503",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "error C:pkg@v1.2/index.json",
        "error C:pkg@v1.2/index.json"
    )]
    [InlineData(
        "error c:pkg@v1/index.json",
        "error c:pkg@v1/index.json"
    )]
    public void RedactText_RemovesLexicalSecretsAndKeepsDiagnostics(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactText(input));
    }

    [Fact]
    public void RedactText_HandlesDeepNestedHttpMarkersLinearly()
    {
        var text =
            "https://127.0.0.1/"
            + string.Concat(Enumerable.Repeat("http://a/", 8000))
            + "z";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = Urls.RedactText(text);

        Assert.Equal(text, result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("C:dir@localhost//a b")]
    [InlineData("C:Dir@localhost/path")]
    [InlineData("c:pkg@v1/index.json")]
    [InlineData("C:pkg@v1/index.json")]
    [InlineData("C:pkg@v1.2/index.json")]
    [InlineData("c:pkg@foo.bar/path")]
    [InlineData("c:pkg@localhost/path")]
    [InlineData("foo//a@v1.2/#pkg")]
    public void RedactValue_PreservesValidLocalPaths(string path)
    {
        Assert.Equal(path, Urls.RedactValue(path));
        Assert.Equal(path, Urls.RedactAddress(path));
        Assert.Equal(path, Urls.RedactText(path));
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
    public void RedactUrlAddress_TreatsValueAsUrlWithoutLocalExemption(
        string input,
        string expected
    )
    {
        Assert.Equal(expected, Urls.RedactUrlAddress(input));
    }

    [Fact]
    public void RedactAddress_PreservesDriveRelativeLocalPathWithoutCredentials()
    {
        Assert.Equal("C:dir@localhost//a b", Urls.RedactAddress("C:dir@localhost//a b"));
        Assert.Equal("C:pkg@v1/index.json", Urls.RedactAddress("C:pkg@v1/index.json"));
    }

    [Theory]
    [InlineData("error u:PASS@intranet/a", "error intranet/a")]
    [InlineData("error u:PASS@localhost//a", "error localhost//a")]
    [InlineData("error c:pkg@foo.bar/path", "error c:pkg@foo.bar/path")]
    [InlineData("error c:pkg@localhost/path", "error c:pkg@localhost/path")]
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
    [InlineData(
        "error https://127.0.0.1/a?x=PREFIX{SECRETTAIL}",
        "error https://127.0.0.1/a"
    )]
    [InlineData(
        "http://user:PASS WORD@127.0.0.1/a?sig=SEC",
        "http://127.0.0.1/a"
    )]
    [InlineData(
        "https:/user:PASS WORD@127.0.0.1/a?sig=SEC",
        "https:/127.0.0.1/a"
    )]
    [InlineData(
        "https:/user:PASS/PART/WORD@127.0.0.1/a?sig=SEC",
        "https:/127.0.0.1/a"
    )]
    [InlineData(
        "https:/user:PASS/@127.0.0.1/a?sig=SEC",
        "https:/127.0.0.1/a"
    )]
    public void RedactValue_RedactsSpacePathsAndMalformedCredentials(
        string input,
        string expected
    )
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
    public void RedactText_HandlesManyQuotedUrlsLinearly()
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
}
