using System.Text;
using System.Text.Json;
using AgentExchange.Hub.Context;

namespace AgentExchange.UnitTests;

/// <summary>ADR-0005: Jira ADF and Confluence storage format become bounded, safe Markdown; AC extraction.</summary>
public sealed class ContextConversionTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static string Text(string text, string? marks = null) =>
        marks is null ? $$"""{"type":"text","text":"{{text}}"}""" : $$"""{"type":"text","text":"{{text}}","marks":[{{marks}}]}""";

    private static string Para(params string[] inline) => $$"""{"type":"paragraph","content":[{{string.Join(',', inline)}}]}""";

    private static string Item(string text) => $$"""{"type":"listItem","content":[{{Para(Text(text))}}]}""";

    private static string Doc(params string[] blocks) => $$"""{"type":"doc","version":1,"content":[{{string.Join(',', blocks)}}]}""";

    // ---------------------------------------------------------------------------------------------------------
    // ADF → Markdown
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void Adf_renders_headings_paragraphs_marks_links_mentions_and_code()
    {
        var doc = Json(Doc(
            """{"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Contract"}]}""",
            Para(Text("Use "), Text("GET /similar", """{"type":"code"}"""), Text(" and "), Text("bold", """{"type":"strong"}"""),
                Text(" per "), Text("guide", """{"type":"link","attrs":{"href":"https://example.com/g"}}"""),
                """{"type":"text","text":" ask "}""", """{"type":"mention","attrs":{"id":"1","text":"@Ana"}}"""),
            """{"type":"codeBlock","attrs":{"language":"json"},"content":[{"type":"text","text":"{\n  \"a\": 1\n}"}]}"""));

        var md = AdfMarkdown.Convert(doc, 10_000, out var truncated);

        Assert.False(truncated);
        Assert.Equal(
            "## Contract\n\nUse `GET /similar` and **bold** per [guide](https://example.com/g) ask @Ana\n\n```json\n{\n  \"a\": 1\n}\n```",
            md);
    }

    [Fact]
    public void Adf_renders_nested_bullet_ordered_and_task_lists()
    {
        var nested = """{"type":"listItem","content":[""" + Para(Text("outer")) + """,{"type":"bulletList","content":[""" + Item("inner") + "]}]}";
        var doc = Json(Doc(
            """{"type":"bulletList","content":[""" + nested + "," + Item("second") + "]}",
            """{"type":"orderedList","attrs":{"order":3},"content":[""" + Item("three") + "," + Item("four") + "]}",
            """{"type":"taskList","content":[{"type":"taskItem","attrs":{"state":"DONE"},"content":[{"type":"text","text":"done"}]},{"type":"taskItem","attrs":{"state":"TODO"},"content":[{"type":"text","text":"todo"}]}]}"""));

        var md = AdfMarkdown.Convert(doc, 10_000, out _);

        Assert.Equal("- outer\n  - inner\n- second\n\n3. three\n4. four\n\n- [x] done\n- [ ] todo", md);
    }

    [Fact]
    public void Adf_drops_unsafe_links_and_handles_unknown_nodes_and_media()
    {
        var doc = Json(Doc(
            Para(Text("click", """{"type":"link","attrs":{"href":"javascript:alert(1)"}}""")),
            """{"type":"mediaSingle","content":[{"type":"media","attrs":{"id":"x"}}]}""",
            """{"type":"someFutureNode","content":[""" + Para(Text("kept text")) + "]}",
            """{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableHeader","content":[""" + Para(Text("a|b")) + """]}]},{"type":"tableRow","content":[{"type":"tableCell","content":[""" + Para(Text("1")) + "]}]}]}"));

        var md = AdfMarkdown.Convert(doc, 10_000, out _);

        Assert.Equal("click\n\n[attachment]\n\nkept text\n\n| a\\|b |\n| --- |\n| 1 |", md);
    }

    [Fact]
    public void Adf_output_is_capped_and_deep_nesting_is_bounded()
    {
        var big = Doc(Enumerable.Range(0, 2000).Select(i => Para(Text("paragraph number " + i))).ToArray());
        var md = AdfMarkdown.Convert(Json(big), 1000, out var truncated);
        Assert.True(truncated);
        Assert.True(md.Length <= 1000);
        Assert.EndsWith("…(truncated)", md, StringComparison.Ordinal);

        var deep = new StringBuilder();
        for (var i = 0; i < 200; i++)
        {
            deep.Append("""{"type":"blockquote","content":[""");
        }

        deep.Append(Para(Text("bottom")));
        deep.Append(string.Concat(Enumerable.Repeat("]}", 200)));
        var bounded = AdfMarkdown.Convert(JsonDocument.Parse(deep.ToString(), new JsonDocumentOptions { MaxDepth = 1000 }).RootElement, 100_000, out _);
        Assert.DoesNotContain("bottom", bounded, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Acceptance criteria
    // ---------------------------------------------------------------------------------------------------------

    private static TrackerIssue Map(string description, JiraSettings? settings = null, string extraFields = "") =>
        JiraIssueMapper.Map(Json(
            """{"key":"DEMO-1","fields":{"summary":"S","status":{"name":"In Progress"},"priority":{"name":"High"},"issuetype":{"name":"Story"},"updated":"2026-10-25T11:05:00.000+0000","description":"""
            + description + extraFields + "}}"), settings ?? new JiraSettings(), "https://example.atlassian.net")!;

    [Fact]
    public void Criteria_come_from_an_acceptance_criteria_heading_which_is_removed_from_the_description()
    {
        var issue = Map(Doc(
            Para(Text("Intro")),
            """{"type":"heading","attrs":{"level":3},"content":[{"type":"text","text":"Acceptance Criteria:"}]}""",
            """{"type":"bulletList","content":[""" + Item("first") + "," + Item("second") + "]}",
            """{"type":"heading","attrs":{"level":3},"content":[{"type":"text","text":"Notes"}]}""",
            Para(Text("after"))));

        Assert.Equal(["first", "second"], issue.AcceptanceCriteria);
        Assert.Equal("Intro\n\n### Notes\n\nafter", issue.Description);
        Assert.Equal("In Progress", issue.Status);
        Assert.Equal("High", issue.Priority);
        Assert.Equal("Story", issue.IssueType);
        Assert.Equal("https://example.atlassian.net/browse/DEMO-1", issue.Url);
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 11, 5, 0, TimeSpan.Zero), issue.Updated);
    }

    [Fact]
    public void Criteria_come_from_a_bold_label_paragraph_followed_by_a_task_list()
    {
        var issue = Map(Doc(
            Para(Text("Body")),
            Para(Text("Acceptance criteria:", """{"type":"strong"}""")),
            """{"type":"taskList","content":[{"type":"taskItem","attrs":{"state":"TODO"},"content":[{"type":"text","text":"badge"}]}]}""",
            Para(Text("Trailing paragraph stays"))));

        Assert.Equal(["badge"], issue.AcceptanceCriteria);
        Assert.Equal("Body\n\nTrailing paragraph stays", issue.Description);
    }

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"adf one"}]}]}]}]}""", "adf one")]
    [InlineData("\"- text one\\n* text two\\n\\n1. text three\"", "text one|text two|text three")]
    [InlineData("""["arr one","arr two"]""", "arr one|arr two")]
    public void Criteria_field_accepts_adf_text_and_arrays_and_wins_over_the_description(string field, string expected)
    {
        var settings = new JiraSettings { AcceptanceCriteriaField = "customfield_10042" };
        var description = Doc(
            """{"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Acceptance criteria"}]}""",
            """{"type":"bulletList","content":[""" + Item("from description") + "]}");

        var issue = Map(description, settings, ",\"customfield_10042\":" + field);

        Assert.Equal(expected.Split('|'), issue.AcceptanceCriteria);
        Assert.Contains("from description", issue.Description, StringComparison.Ordinal); // not stripped when the field is used
        Assert.Contains("customfield_10042", JiraIssueMapper.Fields(settings));
    }

    [Fact]
    public void Criteria_are_capped_in_count_and_length()
    {
        var items = string.Join(',', Enumerable.Range(0, 50).Select(i => Item(new string('x', 600) + i)));
        var issue = Map(Doc(
            """{"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Acceptance criteria"}]}""",
            """{"type":"bulletList","content":[""" + items + "]}"));

        Assert.Equal(JiraIssueMapper.MaxCriteria, issue.AcceptanceCriteria.Count);
        Assert.All(issue.AcceptanceCriteria, c => Assert.True(c.Length <= JiraIssueMapper.MaxCriterionChars));
    }

    [Fact]
    public void Issues_without_key_or_fields_are_skipped()
    {
        Assert.Null(JiraIssueMapper.Map(Json("""{"fields":{}}"""), new JiraSettings(), null));
        Assert.Null(JiraIssueMapper.Map(Json("""{"key":"A-1"}"""), new JiraSettings(), null));
    }

    [Fact]
    public async Task Example_fixture_maps_to_the_demo_epic_with_criteria()
    {
        var path = Path.Combine(RepoRoot(), "examples", "fake-jira", "issues.json");
        var issues = await new FakeJiraAdapter(path, new JiraSettings { ProjectKeys = ["DEMO"], BaseUrl = "https://example.atlassian.net" })
            .SearchAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["DEMO-140", "DEMO-141", "DEMO-142", "DEMO-143", "DEMO-144", "DEMO-145"], issues.Select(i => i.Key));
        var story = issues.Single(i => i.Key == "DEMO-142");
        Assert.Equal(4, story.AcceptanceCriteria.Count);
        Assert.Contains("@Ana Frontend", story.Description, StringComparison.Ordinal);
        Assert.Contains("```json", story.Description, StringComparison.Ordinal);
        Assert.Contains("### Out of scope", story.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("Acceptance criteria", story.Description, StringComparison.Ordinal);
        Assert.Equal(3, issues.Single(i => i.Key == "DEMO-143").AcceptanceCriteria.Count);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Confluence storage → Markdown
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void Storage_renders_common_elements_and_html_entities()
    {
        const string storage = """
            <h1>Scratchpad</h1>
            <p>Owner:&nbsp;<strong>Ben</strong> &amp; <em>Ana</em> &rarr; <a href="https://example.com/x">link</a><br/>next line</p>
            <ul><li>one<ul><li>nested</li></ul></li><li><p>two</p></li></ul>
            <ol><li>first</li><li>second</li></ol>
            <table><tbody><tr><th>Area</th><th>Owner</th></tr><tr><td>API</td><td>Ben</td></tr></tbody></table>
            <pre>raw  code</pre>
            <hr/>
            """;

        var md = StorageMarkdown.Convert(storage, StorageMarkdown.MaxBytes, out var truncated);

        Assert.False(truncated);
        Assert.Equal(
            "# Scratchpad\n\nOwner: **Ben** & *Ana* → [link](https://example.com/x)\nnext line\n\n- one\n  - nested\n- two\n\n1. first\n2. second\n\n"
            + "| Area | Owner |\n| --- | --- |\n| API | Ben |\n\n```\nraw  code\n```\n\n---",
            md);
    }

    [Fact]
    public void Storage_macros_are_reduced_safely_and_mentions_become_text()
    {
        const string storage = """
            <p>Ping <ac:link><ri:user ri:account-id="5570:abc" /><ac:link-body>Ana</ac:link-body></ac:link> and <ac:link><ri:user ri:account-id="x"/></ac:link>,
            see <ac:link><ri:page ri:content-title="API guidelines" /></ac:link>.</p>
            <ac:structured-macro ac:name="code"><ac:parameter ac:name="language">json</ac:parameter><ac:plain-text-body><![CDATA[{"a": "<b>"}]]></ac:plain-text-body></ac:structured-macro>
            <ac:structured-macro ac:name="info"><ac:rich-text-body><p>Decide by Friday.</p></ac:rich-text-body></ac:structured-macro>
            <ac:structured-macro ac:name="html"><ac:plain-text-body><![CDATA[<script>alert(1)</script>]]></ac:plain-text-body></ac:structured-macro>
            <ac:structured-macro ac:name="toc" />
            <ac:structured-macro ac:name="jira"><ac:parameter ac:name="key">DEMO-142</ac:parameter></ac:structured-macro>
            <ac:task-list><ac:task><ac:task-status>complete</ac:task-status><ac:task-body>done it</ac:task-body></ac:task><ac:task><ac:task-status>incomplete</ac:task-status><ac:task-body>to do</ac:task-body></ac:task></ac:task-list>
            <p><a href="javascript:alert(1)">bad link</a><script>evil()</script><ac:image><ri:attachment ri:filename="x.png"/></ac:image></p>
            """;

        var md = StorageMarkdown.Convert(storage, StorageMarkdown.MaxBytes, out _);

        Assert.Contains("Ping @Ana and @someone, see \"API guidelines\".", md, StringComparison.Ordinal);
        Assert.Contains("```json\n{\"a\": \"<b>\"}\n```", md, StringComparison.Ordinal);
        Assert.Contains("> **Info:** Decide by Friday.", md, StringComparison.Ordinal);
        Assert.Contains("[Jira DEMO-142]", md, StringComparison.Ordinal);
        Assert.Contains("- [x] done it\n- [ ] to do", md, StringComparison.Ordinal);
        Assert.Contains("bad link[image]", md, StringComparison.Ordinal);
        Assert.DoesNotContain("alert", md, StringComparison.Ordinal);
        Assert.DoesNotContain("evil", md, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript", md, StringComparison.Ordinal);
    }

    [Fact]
    public void Storage_with_a_dtd_or_malformed_markup_is_not_trusted()
    {
        const string xxe = """<!DOCTYPE x [<!ENTITY e SYSTEM "file:///etc/passwd">]><p>&e;</p>""";
        var md = StorageMarkdown.Convert(xxe, StorageMarkdown.MaxBytes, out _);
        Assert.DoesNotContain("root:", md, StringComparison.Ordinal);

        var broken = StorageMarkdown.Convert("<p>unclosed <strong>bold</p><p>next &amp; more", StorageMarkdown.MaxBytes, out _);
        Assert.Contains("unclosed", broken, StringComparison.Ordinal);
        Assert.Contains("next & more", broken, StringComparison.Ordinal);
        Assert.DoesNotContain("<", broken, StringComparison.Ordinal);
    }

    [Fact]
    public void Storage_output_is_capped_at_32_KiB_of_utf8()
    {
        var storage = string.Concat(Enumerable.Range(0, 3000).Select(i => $"<p>Zeile {i}: Größe ändern — café ☕</p>"));

        var md = StorageMarkdown.Convert(storage, StorageMarkdown.MaxBytes, out var truncated);

        Assert.True(truncated);
        Assert.True(Encoding.UTF8.GetByteCount(md) <= StorageMarkdown.MaxBytes);
        Assert.EndsWith("…(truncated)", md, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Configuration
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void Validation_reports_misconfiguration_without_throwing()
    {
        var paths = new ContextPaths(Path.GetTempPath());

        Assert.Null(ContextValidation.Validate(new JiraSettings(), paths));
        Assert.Contains("Unknown Jira Mode", ContextValidation.Validate(new JiraSettings { Mode = "sometimes" }, paths), StringComparison.Ordinal);
        Assert.Contains("FixturePath", ContextValidation.Validate(new JiraSettings { Mode = "fake" }, paths), StringComparison.Ordinal);
        Assert.Null(ContextValidation.Validate(new ScratchpadSettings { Mode = "fake", FixturePath = "missing-" + Guid.NewGuid() + ".md" }, paths)); // a fetch failure, not config
        Assert.Contains("credentials", ContextValidation.Validate(new JiraSettings { Mode = "cloud", BaseUrl = "https://me:pw@x.atlassian.net", ProjectKeys = ["A"] }, paths), StringComparison.Ordinal);
        Assert.Contains("https", ContextValidation.Validate(new JiraSettings { Mode = "cloud", BaseUrl = "http://x.atlassian.net", ProjectKeys = ["A"] }, paths), StringComparison.Ordinal);
        Assert.Contains("ProjectKeys or Jql", ContextValidation.Validate(new JiraSettings { Mode = "cloud", BaseUrl = "https://x.atlassian.net" }, paths), StringComparison.Ordinal);

        var unsetEnv = "AEX_TEST_UNSET_" + Guid.NewGuid().ToString("N");
        var error = ContextValidation.Validate(new ScratchpadSettings { Mode = "cloud", BaseUrl = "https://x.atlassian.net", PageId = "123", Email = "a@b.c", ApiTokenEnv = unsetEnv }, paths);
        Assert.Contains(unsetEnv, error, StringComparison.Ordinal);
        Assert.Contains("PageId", ContextValidation.Validate(new ScratchpadSettings { Mode = "cloud", BaseUrl = "https://x.atlassian.net", PageId = "abc" }, paths), StringComparison.Ordinal);
    }

    [Fact]
    public void Default_jql_is_built_from_project_keys()
    {
        Assert.Equal("project in (DEMO, OPS) ORDER BY updated DESC", new JiraSettings { ProjectKeys = ["DEMO", "OPS"] }.EffectiveJql());
        Assert.Equal("key = DEMO-1", new JiraSettings { ProjectKeys = ["DEMO"], Jql = " key = DEMO-1 " }.EffectiveJql());
    }

    [Fact]
    public void Relative_fixture_paths_resolve_against_the_base_directory()
    {
        var paths = new ContextPaths(Path.Combine(Path.GetTempPath(), "settings-dir"));
        Assert.Equal(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fake", "a.md")), paths.Resolve("../fake/a.md"));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AgentExchange.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
