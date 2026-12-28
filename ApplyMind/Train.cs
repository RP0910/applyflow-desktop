using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.ApplyMind;

internal sealed record TrainingRecord(string Id, string PatternId, string Category, string QuestionType, string Normalized, string Original);

internal static class Train
{
    private const int Dim = 32;
    private const int Epochs = 40;
    private const double Lr = 0.35;
    private const double L2 = 0.04;

    public static JsonObject TrainFromRecords(List<TrainingRecord> records, string trainedAt, string? previousVersion)
    {
        if (records.Count == 0)
        {
            return Bundle("am-lr-0", trainedAt, 0, 0, 0, 0, [], [], 0, null, [0, 1, 0, 0, 0], 0, null, 1, 0, false);
        }
        var categories = records.Select(r => r.Category).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList();
        var (train, held) = SplitPatterns(records.Select(r => r.PatternId).ToList());
        var trainRows = records.Where(r => train.Contains(r.PatternId)).ToList();
        var heldRows = records.Where(r => held.Contains(r.PatternId)).ToList();
        var usable = trainRows.Count > 0 ? trainRows : records;
        var weights = categories.Select(category => FitBinary(usable.Select(r => (QuestionFeatures(r.Original), r.Category == category ? 1 : 0)).ToList(), Dim)).ToList();

        var pairRows = new List<(double[] X, int Y)>();
        foreach (var query in usable)
            foreach (var candidate in usable)
                pairRows.Add((PairFeatures(query, candidate), query.PatternId == candidate.PatternId ? 1 : 0));
        var rankWeights = pairRows.Count > 0 ? FitBinary(pairRows, PairFeatures(usable[0], usable[0]).Length) : [0d, 1, 0, 0, 0];
        var trainTop = Top1(usable, usable, rankWeights);
        var heldTop = heldRows.Count > 0 ? Top1(heldRows, records, rankWeights) : ((double Rate, int Wrong, int Answerable)?)null;
        var heldOutWrong = heldTop?.Wrong ?? 0;
        var patterns = records.Select(r => r.PatternId).Distinct().Count();
        var n = 0;
        if (!string.IsNullOrEmpty(previousVersion))
        {
            var m = System.Text.RegularExpressions.Regex.Match(previousVersion, @"^am-lr-(\d+)$");
            if (m.Success) n = int.Parse(m.Groups[1].Value);
        }

        var draft = Bundle($"am-lr-{n + 1}", trainedAt, records.Count, patterns, held.Count, heldOutWrong, categories, weights,
            Accuracy(usable, weights, categories), heldRows.Count > 0 ? Accuracy(heldRows, weights, categories) : null,
            rankWeights, trainTop.Answerable > 0 ? trainTop.Rate : 1, heldTop is { Answerable: > 0 } ht ? ht.Rate : null, 1, 0, false);

        if (heldTop is { Answerable: >= 8 })
        {
            var scores = new List<(double[] X, int Y)>();
            foreach (var query in heldRows)
            {
                if (!records.Any(c => c.Id != query.Id && c.PatternId == query.PatternId)) continue;
                var best = double.NegativeInfinity;
                var right = false;
                foreach (var candidate in records)
                {
                    if (candidate.Id == query.Id) continue;
                    var score = RankScore(rankWeights, query, candidate);
                    if (score > best)
                    {
                        best = score;
                        right = candidate.PatternId == query.PatternId;
                    }
                }
                if (best > double.NegativeInfinity) scores.Add(([1, best], right ? 1 : 0));
            }
            if (scores.Count >= 8)
            {
                var fitted = FitBinary(scores, 2);
                draft["calibrator"] = new JsonObject { ["a"] = fitted[1], ["b"] = fitted[0] };
            }
        }

        draft["tierAUnlocked"] = records.Count >= 80 && patterns >= 25 && held.Count >= 20 && (heldTop?.Answerable ?? 0) > 0 && heldOutWrong == 0;
        return draft;
    }

    public static bool ShouldActivate(JsonObject? current, JsonObject next)
    {
        if (current is null) return true;
        if (next["records"].AsInt() > current["records"].AsInt()) return true;
        if (current["reranker"]?["heldOutTop1"] != null && next["reranker"]?["heldOutTop1"] is null) return false;
        static double Score(JsonObject b) => (b["reranker"]?["heldOutTop1"] ?? b["reranker"]?["trainTop1"]).AsNumber() ?? 0;
        return Score(next) + 1e-9 >= Score(current);
    }

    public static double ScorePair(JsonObject? model, TrainingRecord query, TrainingRecord candidate)
    {
        var weights = RankWeights(model);
        return RankScore(weights, query, candidate);
    }

    private static double[] RankWeights(JsonObject? model)
    {
        if (model?["reranker"]?["weights"] is JsonArray arr && arr.Count > 0)
        {
            var weights = new double[arr.Count];
            for (var i = 0; i < arr.Count; i++) weights[i] = arr[i].AsNumber() ?? 0;
            return weights;
        }
        return [0d, 1, 0, 0, 0];
    }

    private static (HashSet<string> Train, HashSet<string> Held) SplitPatterns(List<string> patternIds)
    {
        var ids = patternIds.Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList();
        var held = new HashSet<string>();
        if (ids.Count >= 5)
            for (var i = 0; i < ids.Count; i++)
                if (i % 5 == 4) held.Add(ids[i]);
        return (ids.Where(id => !held.Contains(id)).ToHashSet(), held);
    }

    private static double[] QuestionFeatures(string text)
    {
        var x = new double[Dim];
        x[0] = 1;
        var words = Questions.QuestionWords(text);
        if (words.Count == 0) return x;
        foreach (var w in words)
        {
            var i = 1 + (int)(Fnv(w) % (Dim - 1));
            x[i] += 1;
        }
        var norm = 0d;
        for (var i = 1; i < Dim; i++) norm += x[i] * x[i];
        norm = Math.Sqrt(norm);
        if (norm == 0) norm = 1;
        for (var i = 1; i < Dim; i++) x[i] /= norm;
        return x;
    }

    private static double[] PairFeatures(TrainingRecord query, TrainingRecord candidate)
    {
        var sim = Questions.QuestionSimilarity(query.Original, candidate.Original);
        var qWords = Questions.QuestionWords(query.Normalized);
        var cWords = Questions.QuestionWords(candidate.Normalized).ToHashSet();
        var inter = qWords.Count(w => cWords.Contains(w));
        var overlap = qWords.Count > 0 ? (double)inter / qWords.Count : 0;
        return
        [
            1, sim, overlap,
            query.Category == candidate.Category ? 1 : 0,
            query.QuestionType == candidate.QuestionType ? 1 : 0,
        ];
    }

    private static double RankScore(double[] weights, TrainingRecord query, TrainingRecord candidate) => Sigmoid(Dot(weights, PairFeatures(query, candidate)));

    private static (double Rate, int Wrong, int Answerable) Top1(List<TrainingRecord> rows, List<TrainingRecord> pool, double[] weights)
    {
        var answerable = rows.Where(q => pool.Any(c => c.Id != q.Id && c.PatternId == q.PatternId)).ToList();
        if (answerable.Count == 0) return (0, 0, 0);
        var correct = 0;
        foreach (var query in answerable)
        {
            TrainingRecord? best = null;
            var bestScore = double.NegativeInfinity;
            foreach (var candidate in pool)
            {
                if (candidate.Id == query.Id) continue;
                var score = RankScore(weights, query, candidate);
                if (best is null || score > bestScore)
                {
                    best = candidate;
                    bestScore = score;
                }
            }
            if (best != null && best.PatternId == query.PatternId) correct++;
        }
        return ((double)correct / answerable.Count, answerable.Count - correct, answerable.Count);
    }

    private static double Accuracy(List<TrainingRecord> rows, List<double[]> weights, List<string> categories)
    {
        if (rows.Count == 0) return 0;
        var ok = 0;
        foreach (var row in rows)
        {
            var x = QuestionFeatures(row.Original);
            var best = "general";
            var bestP = 0d;
            for (var i = 0; i < categories.Count; i++)
            {
                var p = Sigmoid(Dot(weights[i], x));
                if (p > bestP) { best = categories[i]; bestP = p; }
            }
            if (best == row.Category) ok++;
        }
        return (double)ok / rows.Count;
    }

    private static double[] FitBinary(List<(double[] X, int Y)> rows, int dim)
    {
        var w = new double[dim];
        for (var epoch = 0; epoch < Epochs; epoch++)
        {
            foreach (var row in rows)
            {
                var err = Sigmoid(Dot(w, row.X)) - row.Y;
                for (var i = 0; i < dim; i++) w[i] -= Lr * (err * row.X[i] + L2 * w[i]);
            }
        }
        return w;
    }

    private static JsonObject Bundle(string version, string trainedAt, int records, int patterns, int heldOutPatterns, int heldOutWrong,
        List<string> categories, List<double[]> weights, double trainAccuracy, double? heldOutAccuracy,
        double[] rankWeights, double trainTop1, double? heldOutTop1, double a, double b, bool tierA)
    {
        var catArr = new JsonArray();
        foreach (var c in categories) catArr.Add(c);
        var wArr = new JsonArray();
        foreach (var w in weights)
        {
            var row = new JsonArray();
            foreach (var v in w) row.Add(v);
            wArr.Add(row);
        }
        var rank = new JsonArray();
        foreach (var v in rankWeights) rank.Add(v);
        return new JsonObject
        {
            ["version"] = version,
            ["trainedAt"] = trainedAt,
            ["records"] = records,
            ["patterns"] = patterns,
            ["heldOutPatterns"] = heldOutPatterns,
            ["heldOutWrong"] = heldOutWrong,
            ["classifier"] = new JsonObject
            {
                ["categories"] = catArr,
                ["dim"] = Dim,
                ["weights"] = wArr,
                ["trainAccuracy"] = trainAccuracy,
                ["heldOutAccuracy"] = heldOutAccuracy,
            },
            ["reranker"] = new JsonObject { ["weights"] = rank, ["trainTop1"] = trainTop1, ["heldOutTop1"] = heldOutTop1 },
            ["calibrator"] = new JsonObject { ["a"] = a, ["b"] = b },
            ["tierAUnlocked"] = tierA,
        };
    }

    private static uint Fnv(string text)
    {
        uint h = 2166136261;
        foreach (var ch in text)
        {
            h ^= ch;
            h *= 16777619;
        }
        return h;
    }

    private static double Sigmoid(double z)
    {
        var c = Math.Max(-20, Math.Min(20, z));
        return 1 / (1 + Math.Exp(-c));
    }

    private static double Dot(double[] w, double[] x)
    {
        var z = 0d;
        for (var i = 0; i < w.Length && i < x.Length; i++) z += w[i] * x[i];
        return z;
    }

}
