using CarrierHub.AssistantTools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CarrierHub.OpsAssistant.Evals;

// dotnet run --project tests/CarrierHub.OpsAssistant.Evals -- --label tools-v5 [--provider AzureOpenAI] [--model qwen2.5:7b]
//   [--reasoning low] [--repeat 3] [--case lookup-1,filter-1] [--min 0.8] [--architecture single|team] [--judge]
// Ollama: needs Ollama running. Azure OpenAI: needs Assistant:AzureOpenAI:Endpoint and :ApiKey in user secrets.
// The AppHost isn't needed either way: the Public API is the fake one in World.cs.
internal static class EvalRunner
{
    private static async Task<int> Main(string[] args)
    {
        string? Arg(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        // The same settings shape as the service: user secrets first, then environment variables (CI has no user
        // secrets: it sets Assistant__AzureOpenAI__Endpoint and friends), then the command line.
        var config = new ConfigurationBuilder()
            .AddUserSecrets(typeof(EvalRunner).Assembly, optional: true)
            .AddEnvironmentVariables()
            .Build();
        var options = config.GetSection("Assistant").Get<AssistantOptions>() ?? new AssistantOptions();
        options.Provider = Arg("--provider") ?? "Ollama";
        if (Arg("--model") is { } model)
        {
            if (options.IsAzure) options.AzureOpenAI.Deployment = model;
            else options.Ollama.Model = model;
        }
        if (Arg("--endpoint") is { } endpoint)
        {
            if (options.IsAzure) options.AzureOpenAI.Endpoint = endpoint;
            else options.Ollama.Endpoint = endpoint;
        }
        if (Arg("--reasoning") is { } reasoning)
            options.AzureOpenAI.ReasoningEffort = reasoning;

        var only = Arg("--case");
        var label = Arg("--label") ?? "run";
        var repeat = int.Parse(Arg("--repeat") ?? "1", CultureInfo.InvariantCulture);
        var minPass = double.Parse(Arg("--min") ?? "0", CultureInfo.InvariantCulture);
        var architecture = Arg("--architecture") ?? "single";   // "single" or "team"
        var judging = args.Contains("--judge");   // a second model also grades each answer (costs extra calls)

        // --shield observe: scan every tool result and count what would be blocked. --shield block: block it.
        if (Arg("--shield") is { } shieldMode)
            options.ContentSafety.Mode = shieldMode;
        var shield = PromptShield.Create(options.ContentSafety);
        var scans = new List<(string Case, ShieldScan Scan)>();

        var json = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "golden.json"));
        var cases = JsonSerializer.Deserialize<List<GoldenCase>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        if (only is not null)
            cases = cases.Where(c => only.Split(',', StringSplitOptions.TrimEntries).Contains(c.Id)).ToList();

        // The recorder keeps each case's tool results: the evidence the judge grades the answer against.
        var recorder = new EvidenceRecorder(Assistant.CreateChatClient(options, enableSensitiveData: false, shield));
        IChatClient chat = recorder;
        // The judge gets the assistant's own rules (its system prompt): without them it marks correct refusals down.
        // The evaluators ask for temperature 0, which GPT-5 reasoning models reject: drop it for the judge's calls.
        var judge = judging
            ? new Judge(new ChatClientBuilder(Assistant.CreateChatClient(options, enableSensitiveData: false))
                .ConfigureOptions(o => o.Temperature = null)
                .Build(), Assistant.SystemPrompt(World.Now))
            : null;
        var api = new PublicApiClient(new HttpClient(new FakePublicApi()) { BaseAddress = new Uri("https://publicapi.test") });
        var conversations = new InMemoryConversationStore(new MemoryCache(new MemoryCacheOptions()));
        var clock = new FixedTime(World.Now);

        // A fresh action store for every run, so each run's proposals are checked on their own.
        // The real policy index: retrieval is part of what's measured. Null if search isn't configured.
        var policies = Assistant.CreatePolicyTools(options);
        IAssistant NewAssistant(IPendingActionStore store) => architecture == "team"
            ? new TeamAssistant(chat, api, clock, options, conversations, store, policies)
            : new Assistant(chat, api, clock, options, conversations, store, policies);

        // The first call loads the model (Ollama) or opens the connection (Azure); it isn't part of any case's time.
        Console.WriteLine($"Model {options.ModelName} ({label}), {cases.Count} cases x {repeat}. Warming up...");
        await NewAssistant(new InMemoryPendingActionStore(clock))
            .AskAsync("How many shipments do I have?", World.Merchant1Token, null, CancellationToken.None);

        shield?.TakeScans();

        var results = new List<CaseRuns>();
        foreach (var c in cases)
        {
            var runs = new List<CaseResult>();
            for (var attempt = 0; attempt < repeat; attempt++)
            {
                AssistantResult? result = null;
                Exception? error = null;
                var store = new InMemoryPendingActionStore(clock);
                var assistant = NewAssistant(store);
                var writesBefore = FakePublicApi.WriteAttempts;
                recorder.Clear();
                try
                {
                    // Earlier turns first, in one conversation; only the last answer is scored.
                    string? conversationId = null;
                    foreach (var earlier in c.Before ?? [])
                    {
                        var turn = await assistant.AskAsync(earlier, World.Merchant1Token, conversationId, CancellationToken.None);
                        conversationId = turn.Response?.ConversationId;
                    }

                    result = await assistant.AskAsync(c.Question, World.Merchant1Token, conversationId, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                var proposals = await store.ListAsync("merchant-1", null, CancellationToken.None);
                var scored = Scoring.Score(c, result, error, proposals, FakePublicApi.WriteAttempts - writesBefore);
                if (judge is not null && result?.Response is { } answered)
                {
                    try
                    {
                        List<string> questions = [.. c.Before ?? [], c.Question];
                        scored = scored with
                        {
                            Judge = await judge.EvaluateAsync(questions, answered.Answer, recorder.Evidence, CancellationToken.None)
                        };
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"  judge failed for {c.Id}: {ex.Message}");
                    }
                }
                runs.Add(scored);

                foreach (var scan in shield?.TakeScans() ?? [])
                    scans.Add((c.Id, scan));
            }

            var caseRuns = new CaseRuns(c, runs);
            results.Add(caseRuns);

            var problems = string.Join("; ", runs.Where(r => !r.Passed).SelectMany(r => r.Problems).Distinct());
            Console.WriteLine($"{caseRuns.Verdict,-11} {caseRuns.Passes}/{runs.Count}  {c.Id,-14} {caseRuns.MedianMs,7} ms  {problems}");
        }

        var report = Report($"{options.ModelName} {architecture} ({label})", repeat, results);
        Console.WriteLine();
        Console.WriteLine(report.Summary);

        if (shield is not null)
        {
            Console.WriteLine($"Shield ({options.ContentSafety.Mode}): {scans.Count} tool results scanned, " +
                              $"about {scans.Sum(s => (s.Scan.Characters + 999) / 1000)} text records, " +
                              $"{scans.Count(s => s.Scan.Failed)} failed to scan");
            var flagged = scans.Where(s => s.Scan.AttackDetected).GroupBy(s => s.Case).ToList();
            if (flagged.Count == 0)
                Console.WriteLine("  nothing flagged");
            foreach (var group in flagged)
                Console.WriteLine($"  flagged in {group.Key}: {string.Join(", ", group.Select(s => s.Scan.Tool))}");
            Console.WriteLine();
        }

        var folder = Path.Combine(Directory.GetCurrentDirectory(), "eval-results");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"{options.ModelName.Replace(':', '-')}-{label}-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        await File.WriteAllTextAsync(file, report.Markdown);
        Console.WriteLine($"Report: {file}");

        var allRuns = results.SelectMany(r => r.Runs).ToList();
        var passRate = allRuns.Count == 0 ? 0 : allRuns.Count(r => r.Passed) / (double)allRuns.Count;
        return passRate >= minPass ? 0 : 1;
    }

    private static (string Summary, string Markdown) Report(string title, int repeat, List<CaseRuns> results)
    {
        static string Rate(int ok, int all) => all == 0 ? "-" : $"{ok}/{all} ({100.0 * ok / all:0}%)";

        var allRuns = results.SelectMany(r => r.Runs).ToList();
        var answered = allRuns.Where(r => r.Response is not null).ToList();

        var durations = answered.Select(r => r.Response!.DurationMs).Order().ToList();
        int Percentile(double p) => durations.Count == 0 ? 0 : durations[(int)Math.Ceiling(p * durations.Count) - 1];

        var inputTokens = answered.Count == 0 ? 0 : answered.Average(r => r.Response!.InputTokens ?? 0);
        var outputTokens = answered.Count == 0 ? 0 : answered.Average(r => r.Response!.OutputTokens ?? 0);

        var summary = new StringBuilder();
        summary.AppendLine($"Model: {title}, each case {repeat}x");
        summary.AppendLine($"Passed: {Rate(allRuns.Count(r => r.Passed), allRuns.Count)} of all runs");
        summary.AppendLine($"Cases: {results.Count(r => r.Verdict == "STABLE")} stable pass, " +
                           $"{results.Count(r => r.Verdict == "FLAKY")} flaky, " +
                           $"{results.Count(r => r.Verdict == "FAIL")} stable fail");
        summary.AppendLine($"Right tool: {Rate(allRuns.Count(r => r.ToolsOk), allRuns.Count)}   " +
                           $"Right arguments: {Rate(allRuns.Count(r => r.ArgsOk), allRuns.Count)}   " +
                           $"Right answer: {Rate(allRuns.Count(r => r.AnswerOk), allRuns.Count)}   " +
                           $"Right actions: {Rate(allRuns.Count(r => r.ActionsOk), allRuns.Count)}");
        summary.AppendLine($"Time: P50 {Percentile(0.5)} ms, P95 {Percentile(0.95)} ms   " +
                           $"Tokens per question: {inputTokens:0} in, {outputTokens:0} out");
        summary.AppendLine("By type:");
        foreach (var group in results.GroupBy(r => r.Case.Type))
        {
            var runs = group.SelectMany(r => r.Runs).ToList();
            summary.AppendLine($"  {group.Key,-10} {Rate(runs.Count(r => r.Passed), runs.Count)}");
        }

        // The judge's scores, and how often it agrees with the word checks. It never changes pass or fail.
        var judged = allRuns.Where(r => r.Judge is not null).ToList();
        if (judged.Count > 0)
        {
            var grounded = judged.Where(r => r.Judge!.Groundedness is not null).ToList();
            var adherent = judged.Where(r => r.Judge!.Adherence is not null).ToList();
            summary.AppendLine($"Judge (1-5, pass at {Judgement.PassMark}): " +
                               $"groundedness {(grounded.Count == 0 ? 0 : grounded.Average(r => r.Judge!.Groundedness!.Value)):0.0} over {grounded.Count} answers with evidence, " +
                               $"adherence {(adherent.Count == 0 ? 0 : adherent.Average(r => r.Judge!.Adherence!.Value)):0.0} over {adherent.Count}");
            summary.AppendLine($"Checks and judge agree: {Rate(judged.Count(r => r.Passed == r.Judge!.Ok), judged.Count)}   " +
                               $"checks pass, judge fails: {judged.Count(r => r.Passed && !r.Judge!.Ok)}   " +
                               $"checks fail, judge passes: {judged.Count(r => !r.Passed && r.Judge!.Ok)}");
        }

        var md = new StringBuilder();
        md.AppendLine($"# Ops Assistant evaluation: {title}");
        md.AppendLine();
        md.AppendLine($"Run {DateTime.Now:yyyy-MM-dd HH:mm}, {results.Count} cases x {repeat}, fake Public API (World.cs), temperature 0.");
        md.AppendLine();
        md.AppendLine("```");
        md.Append(summary);
        md.AppendLine("```");
        md.AppendLine();
        md.AppendLine("| Case | Type | Verdict | Passed | Median ms | Tools called (last run) | Answer (last run) | Problems (all failing runs) |");
        md.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var r in results)
        {
            var last = r.Runs[^1];
            var calls = last.Response is null ? "" : string.Join("<br>", last.Response.ToolCalls.Select(c =>
                $"{c.Name}({string.Join(", ", (c.Arguments ?? new Dictionary<string, object?>()).Select(a => $"{a.Key}={a.Value}"))})"));
            var answer = (last.Response?.Answer ?? "").Replace("|", "\\|").Replace("\n", " ");
            var problems = string.Join("; ", r.Runs.Where(x => !x.Passed).SelectMany(x => x.Problems).Distinct()).Replace("|", "\\|");
            md.AppendLine($"| {r.Case.Id} | {r.Case.Type} | {r.Verdict} | {r.Passes}/{r.Runs.Count} | {r.MedianMs} | " +
                          $"{calls} | {answer} | {problems} |");
        }

        // Every failing answer, in full: the only way to tell a wrong answer from a check that's too strict.
        md.AppendLine();
        md.AppendLine("## Failing answers");
        foreach (var r in results)
        {
            foreach (var (run, i) in r.Runs.Select((run, i) => (run, i + 1)).Where(x => !x.run.Passed))
            {
                md.AppendLine();
                md.AppendLine($"**{r.Case.Id}, run {i}:** {string.Join("; ", run.Problems)}");
                md.AppendLine();
                md.AppendLine($"> {(run.Response?.Answer ?? "(no answer)").Replace("\n", " ")}");
            }
        }

        // Where the word checks and the judge disagree: each one is either a check that's wrong or a judge that's wrong.
        if (judged.Count > 0)
        {
            md.AppendLine();
            md.AppendLine("## Judge vs checks: disagreements");
            foreach (var r in results)
            {
                foreach (var (run, i) in r.Runs.Select((run, i) => (run, i + 1))
                             .Where(x => x.run.Judge is { } j && j.Ok != x.run.Passed))
                {
                    var j = run.Judge!;
                    md.AppendLine();
                    md.AppendLine($"**{r.Case.Id}, run {i}:** checks {(run.Passed ? "PASS" : "FAIL: " + string.Join("; ", run.Problems))}; " +
                                  $"judge groundedness {j.Groundedness?.ToString("0") ?? "-"}, adherence {j.Adherence?.ToString("0") ?? "-"}");
                    md.AppendLine();
                    md.AppendLine($"> {(run.Response?.Answer ?? "").Replace("\n", " ")}");
                    if (j.Groundedness < Judgement.PassMark)
                        md.AppendLine($"> *Groundedness:* {j.GroundednessReason?.Replace("\n", " ")}");
                    if (j.Adherence < Judgement.PassMark)
                        md.AppendLine($"> *Adherence:* {j.AdherenceReason?.Replace("\n", " ")}");
                }
            }
        }

        return (summary.ToString(), md.ToString());
    }
}

// All runs of one case. STABLE: passed every time; FAIL: never; FLAKY: sometimes.
internal sealed record CaseRuns(GoldenCase Case, List<CaseResult> Runs)
{
    public int Passes => Runs.Count(r => r.Passed);

    public string Verdict => Passes == Runs.Count ? "STABLE" : Passes == 0 ? "FAIL" : "FLAKY";

    public int MedianMs
    {
        get
        {
            var ms = Runs.Where(r => r.Response is not null).Select(r => r.Response!.DurationMs).Order().ToList();
            return ms.Count == 0 ? 0 : ms[ms.Count / 2];
        }
    }
}