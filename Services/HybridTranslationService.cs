using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TeencodeTranslator.Data;
using TeencodeTranslator.DataStructures;
using TeencodeTranslator.Models;

namespace TeencodeTranslator.Services
{
    internal class RagDisambiguationCandidate
    {
        public int TokenIndex { get; set; }
        public DictionaryItem Item { get; set; } = null!;
        public string LeadingPunctuation { get; set; } = string.Empty;
        public string TrailingPunctuation { get; set; } = string.Empty;
        public double LiteralScore { get; set; }
        public double SlangScore { get; set; }
    }

    internal class HybridTranslationService : IDisposable
    {
        // Singleton an toàn đa luồng: đảm bảo Cây Trie, Model Embedding và Qwen 1.5B chỉ nạp ĐÚNG 1 LẦN
        private static readonly Lazy<HybridTranslationService> _instance =
            new Lazy<HybridTranslationService>(() => new HybridTranslationService());

        public static HybridTranslationService Instance => _instance.Value;

        private readonly Trie _teencodeTrie;
        private List<DictionaryItem> _dictionaryList;
        private readonly LocalVectorSearchService _vectorSearchService;
        private readonly LocalQwenService _localQwenService;
        private readonly SemaphoreSlim _vectorInitLock = new SemaphoreSlim(1, 1);
        private bool _vectorsInitialized;
        private bool _disposed;

        // Constructor private để ngăn việc gọi new HybridTranslationService() nhiều lần ở View/ViewModel
        private HybridTranslationService()
        {
            _teencodeTrie = new Trie();
            _dictionaryList = new List<DictionaryItem>();
            _vectorSearchService = new LocalVectorSearchService();
            _localQwenService = new LocalQwenService();
            InitializeTrieData();
        }

        private void InitializeTrieData()
        {
            using (var dbContext = new AppDbContext())
            {
                _dictionaryList = dbContext.DictionaryItems.ToList();
                foreach (var item in _dictionaryList)
                {
                    _teencodeTrie.Insert(item);
                }

                // Nạp sẵn các vector đã lưu từ SQL Server lên RAM (chưa cần gọi model embedding nếu DB đã có sẵn)
                _vectorSearchService.LoadCachedVectorsFromDatabase(_dictionaryList);

                System.Diagnostics.Debug.WriteLine(
                    $"[Hệ thống] Đã nạp {_dictionaryList.Count} từ vào Cây Trie (MaxPhrase={_teencodeTrie.MaxPhraseWordCount}).");
            }
        }

        /// <summary>
        /// Đảm bảo mọi từ có 2 lớp nghĩa (HasDualContext) đều đã có vector embedding sẵn trong RAM & DB.
        /// Dùng SemaphoreSlim để tránh tính toán trùng nếu người dùng bấm dịch liên tiếp ở lần chạy đầu.
        /// </summary>
        private async Task EnsureVectorsReadyAsync()
        {
            if (_vectorsInitialized)
                return;

            await _vectorInitLock.WaitAsync();
            try
            {
                if (_vectorsInitialized)
                    return;

                await _vectorSearchService.EnsureEmbeddingsComputedAsync(_dictionaryList);
                _vectorsInitialized = true;
            }
            finally
            {
                _vectorInitLock.Release();
            }
        }

        /// <summary>
        /// Rút gọn ký tự kéo dài ở đuôi theo đúng nhóm nguyên âm cùng gốc.
        /// Bảo toàn 100% các từ có nguyên âm đôi như "mưa", "cảo", "buổi" và cắt gọn "quáaa" -> "quá".
        /// </summary>
        private string CleanTeencodeWord(string word)
        {
            if (string.IsNullOrWhiteSpace(word) || word.Length <= 2)
                return word;

            if (_teencodeTrie.Search(word) != null)
                return word;

            string cleaned = Regex.Replace(word, @"(.)\1+$", "$1", RegexOptions.IgnoreCase);

            cleaned = Regex.Replace(cleaned, @"([áàảãạăắằẳẵặâấầẩẫậ])[aăâ]+$", "$1", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"([éèẻẽẹêếềểễệ])[eê]+$", "$1", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"([íìỉĩị])i+$", "$1", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"([óòỏõọôốồổỗộơớờởỡợ])[oôơ]+$", "$1", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"([úùủũụ])u+$", "$1", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"([ứừửữự])ư+$", "$1", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"([ýỳỷỹỵ])y+$", "$1", RegexOptions.IgnoreCase);

            return cleaned;
        }

        // [LƯU ĐỒ: Calculate Levenshtein distance between U and C]
        private int ComputeLevenshteinDistance(string s, string t)
        {
            int n = s.Length;
            int m = t.Length;
            int[,] d = new int[n + 1, m + 1];

            if (n == 0) return m;
            if (m == 0) return n;

            for (int i = 0; i <= n; i++) d[i, 0] = i;
            for (int j = 0; j <= m; j++) d[0, j] = j;

            for (int i = 1; i <= n; i++)
            {
                for (int j = 1; j <= m; j++)
                {
                    int cost = (t[j - 1] == s[i - 1]) ? 0 : 1;
                    d[i, j] = Math.Min(
                        Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                        d[i - 1, j - 1] + cost);
                }
            }
            return d[n, m];
        }

        private bool ShouldAttemptFuzzyMatch(string word)
        {
            if (string.IsNullOrWhiteSpace(word) || word.Length <= 3)
                return false;

            // 1. Từ đã có dấu tiếng Việt hợp lệ -> không chạy Levenshtein
            if (Regex.IsMatch(word, @"[à-ỹđ]", RegexOptions.IgnoreCase))
                return false;

            // 2. Nếu là âm tiết tiếng Việt không dấu chuẩn (VD: "nghe", "xong", "ngay", "nhau", "quen"...)
            //    thì KHÔNG ép chạy Levenshtein để tránh khớp nhầm vào teencode như "nthe", "xog"
            bool isValidVietnameseSyllable = Regex.IsMatch(
                word,
                @"^(ngh|ng|nh|ch|tr|th|ph|kh|gh|gi|qu|[bcdfghklmnpqrstvwxy])?[aeiouy]+(ng|nh|ch|[cmnpt])?$",
                RegexOptions.IgnoreCase);

            if (isValidVietnameseSyllable && !Regex.IsMatch(word, @"[fjwz0-9]", RegexOptions.IgnoreCase))
                return false;

            // 3. Với các từ ngắn 4 ký tự không rõ ràng, tránh đổi 1/4 ký tự gây sai nghĩa
            if (word.Length == 4 && !Regex.IsMatch(word, @"[fjwz0-9]", RegexOptions.IgnoreCase))
                return false;

            return true;
        } 

        private string GetPrimaryMeaning(string standardMeaning)
        {
            if (string.IsNullOrWhiteSpace(standardMeaning))
                return string.Empty;

            var parts = standardMeaning.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            return parts[0].Trim();
        }

        // [LƯU ĐỒ: Start]
        public async Task<string> ProcessSentenceAsync(string inputSentence, string? referenceSentence = null)
        {
            // [LƯU ĐỒ: Input sentence S]
            if (string.IsNullOrWhiteSpace(inputSentence))
                return string.Empty;

            await EnsureVectorsReadyAsync();

            string[] rawTokens = inputSentence.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            List<string> normalizedWords = new List<string>();
            var dualContextCandidates = new List<RagDisambiguationCandidate>();

            int idx = 0;
            while (idx < rawTokens.Length)
            {
                // [LƯU ĐỒ: Retrieve candidate words from Teencode Trie for S]
                // Quét cụm dài nhất trước (3 từ -> 2 từ -> 1 từ) dựa vào MaxPhraseWordCount của Cây Trie
                bool matchedPhrase = false;
                int maxLen = Math.Min(_teencodeTrie.MaxPhraseWordCount, rawTokens.Length - idx);

                for (int len = maxLen; len >= 2; len--)
                {
                    string leadingPunct = Regex.Match(rawTokens[idx], @"^[^\w\d]+").Value;
                    string trailingPunct = Regex.Match(rawTokens[idx + len - 1], @"[^\w\d]+$").Value;

                    var cleanedParts = new List<string>(len);
                    for (int k = 0; k < len; k++)
                    {
                        string cleanedToken = Regex.Replace(rawTokens[idx + k], @"^[^\w\d]+|[^\w\d]+$", "").ToLower();
                        cleanedParts.Add(CleanTeencodeWord(cleanedToken));
                    }

                    string candidatePhrase = string.Join(" ", cleanedParts);
                    var phraseMatch = _teencodeTrie.Search(candidatePhrase);

                    if (phraseMatch != null)
                    {
                        if (phraseMatch.HasDualContext)
                        {
                            // Giữ nguyên ở Tầng 1, đưa vào danh sách kiểm tra bằng Vector Search
                            normalizedWords.Add(leadingPunct + candidatePhrase + trailingPunct);
                            dualContextCandidates.Add(new RagDisambiguationCandidate
                            {
                                TokenIndex = normalizedWords.Count - 1,
                                Item = phraseMatch,
                                LeadingPunctuation = leadingPunct,
                                TrailingPunctuation = trailingPunct
                            });
                        }
                        else
                        {
                            // Teencode / từ đơn nghĩa -> chuẩn hóa thẳng 1-đổi-1 ở Tầng 1
                            normalizedWords.Add(leadingPunct + GetPrimaryMeaning(phraseMatch.StandardMeaning) + trailingPunct);
                        }

                        idx += len;
                        matchedPhrase = true;
                        break;
                    }
                }

                if (matchedPhrase)
                    continue;

                // Xử lý token đơn lẻ
                string currentRaw = rawTokens[idx];
                string leadingPunctSingle = Regex.Match(currentRaw, @"^[^\w\d]+").Value;
                string trailingPunctSingle = Regex.Match(currentRaw, @"[^\w\d]+$").Value;
                string rawCleanWord = Regex.Replace(currentRaw, @"^[^\w\d]+|[^\w\d]+$", "").ToLower();

                if (string.IsNullOrEmpty(rawCleanWord))
                {
                    normalizedWords.Add(currentRaw);
                    idx++;
                    continue;
                }

                string cleanWord = CleanTeencodeWord(rawCleanWord);
                var foundItem = _teencodeTrie.Search(cleanWord);

                if (foundItem != null)
                {
                    if (foundItem.HasDualContext)
                    {
                        normalizedWords.Add(leadingPunctSingle + cleanWord + trailingPunctSingle);
                        dualContextCandidates.Add(new RagDisambiguationCandidate
                        {
                            TokenIndex = normalizedWords.Count - 1,
                            Item = foundItem,
                            LeadingPunctuation = leadingPunctSingle,
                            TrailingPunctuation = trailingPunctSingle
                        });
                    }
                    else
                    {
                        normalizedWords.Add(leadingPunctSingle + GetPrimaryMeaning(foundItem.StandardMeaning) + trailingPunctSingle);
                    }
                }
                else
                {
                    // [LƯU ĐỒ: Unmatched tokens U & Candidate words C]
                    if (ShouldAttemptFuzzyMatch(cleanWord))
                    {
                        DictionaryItem? bestMatch = null;
                        int minDistance = int.MaxValue;
                        int threshold = 1;

                        List<DictionaryItem> candidateWords = _teencodeTrie.RetrieveCandidateWords(cleanWord, threshold);

                        // [LƯU ĐỒ: Calculate Levenshtein distance between U and C]
                        foreach (var candidate in candidateWords)
                        {
                            if (string.IsNullOrEmpty(candidate.Slang) || candidate.Slang.Length <= 3)
                                continue;

                            int dist = ComputeLevenshteinDistance(cleanWord, candidate.Slang.ToLower());
                            if (dist < minDistance)
                            {
                                minDistance = dist;
                                bestMatch = candidate;
                            }
                        }

                        if (bestMatch != null && minDistance <= threshold)
                        {
                            if (bestMatch.HasDualContext)
                            {
                                normalizedWords.Add(leadingPunctSingle + cleanWord + trailingPunctSingle);
                                dualContextCandidates.Add(new RagDisambiguationCandidate
                                {
                                    TokenIndex = normalizedWords.Count - 1,
                                    Item = bestMatch,
                                    LeadingPunctuation = leadingPunctSingle,
                                    TrailingPunctuation = trailingPunctSingle
                                });
                            }
                            else
                            {
                                normalizedWords.Add(leadingPunctSingle + GetPrimaryMeaning(bestMatch.StandardMeaning) + trailingPunctSingle);
                            }
                        }
                        else
                        {
                            normalizedWords.Add(leadingPunctSingle + cleanWord + trailingPunctSingle);
                        }
                    }
                    else
                    {
                        normalizedWords.Add(leadingPunctSingle + cleanWord + trailingPunctSingle);
                    }
                }

                idx++;
            }

            // [LƯU ĐỒ: Rule-normalized sentence]
            string ruleNormalizedSentence = string.Join(" ", normalizedWords);

            // [LƯU ĐỒ: Is context disambiguation required?]
            // Dùng Local Vector Search (Contrastive Cosine Similarity) thay hoàn toàn cho cờ IsAmbiguous & Regex hardcode
            List<RagDisambiguationCandidate> ragTargets = await _vectorSearchService
                .FilterCandidatesRequiringDisambiguationAsync(ruleNormalizedSentence, dualContextCandidates);

            bool needsAI = ragTargets.Count > 0;
            if (needsAI)
            {
                // [LƯU ĐỒ: Nhánh YES -> Execute Seq2Seq/LLM inference with context (RAG với Qwen Local)]
                System.Diagnostics.Debug.WriteLine(
                    $"[Tầng 2 - RAG] Vector Search chọn {ragTargets.Count} từ cần khử nhập nhằng, đang gọi Qwen Local...");

                var decisions = await _localQwenService.DisambiguateWithRagAsync(ruleNormalizedSentence, ragTargets);

                foreach (var target in ragTargets)
                {
                    if (decisions.TryGetValue(target.TokenIndex, out var decision) && decision.IsSlang)
                    {
                        string replacement = !string.IsNullOrWhiteSpace(decision.Replacement)
                            ? decision.Replacement.Trim()
                            : GetPrimaryMeaning(target.Item.StandardMeaning);

                        normalizedWords[target.TokenIndex] =
                            target.LeadingPunctuation + replacement + target.TrailingPunctuation;
                    }
                    // Nếu Qwen kết luận IsSlang == false -> bảo toàn từ gốc, tuyệt đối không ghi đè thành nghĩa lóng
                }
            }

            // [LƯU ĐỒ: Context-disambiguated sentence (nếu nhánh YES) / đi thẳng từ nhánh NO]
            string finalNormalizedSentence = string.Join(" ", normalizedWords);

            // [LƯU ĐỒ: Evaluate normalization quality -> BLEU and ROUGE metric scores]
            var (bleuScore, rougeLScore) = EvaluateNormalizationQuality(
                finalNormalizedSentence,
                referenceSentence ?? ruleNormalizedSentence);

            System.Diagnostics.Debug.WriteLine("=== KẾT QUẢ KIẾN TRÚC HYBRID LOCAL (TRIE + VECTOR SEARCH + RAG QWEN) ===");
            System.Diagnostics.Debug.WriteLine($"Câu gốc (Input S): {inputSentence}");
            System.Diagnostics.Debug.WriteLine($"Câu chuẩn hóa Tầng 1 (Rule-normalized): {ruleNormalizedSentence}");
            System.Diagnostics.Debug.WriteLine($"Câu chuẩn hóa cuối cùng (Final Output): {finalNormalizedSentence}");
            System.Diagnostics.Debug.WriteLine($"Nhánh hình thoi: {(needsAI ? "YES (Vector Search -> RAG Qwen Local)" : "NO (Chỉ dùng Rule-based)")}");
            System.Diagnostics.Debug.WriteLine($"[Đánh giá chất lượng] BLEU Score: {bleuScore:F4} | ROUGE-L Score: {rougeLScore:F4}");
            System.Diagnostics.Debug.WriteLine("========================================================================");

            return finalNormalizedSentence;
        }

        // [LƯU ĐỒ: Khối "Evaluate normalization quality" & "BLEU and ROUGE metric scores"]
        public (double BleuScore, double RougeLScore) EvaluateNormalizationQuality(string candidateSentence, string referenceSentence)
        {
            if (string.IsNullOrWhiteSpace(candidateSentence) || string.IsNullOrWhiteSpace(referenceSentence))
                return (0.0, 0.0);

            string[] candTokens = candidateSentence.ToLower().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string[] refTokens = referenceSentence.ToLower().Split(' ', StringSplitOptions.RemoveEmptyEntries);

            if (candTokens.Length == 0 || refTokens.Length == 0)
                return (0.0, 0.0);

            int lcsLength = ComputeLCSTokens(candTokens, refTokens);
            double precisionLcs = (double)lcsLength / candTokens.Length;
            double recallLcs = (double)lcsLength / refTokens.Length;
            double rougeL = (precisionLcs + recallLcs > 0)
                ? (2 * precisionLcs * recallLcs) / (precisionLcs + recallLcs)
                : 0.0;

            var refCounts = refTokens.GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
            int clippedMatches = 0;
            foreach (var word in candTokens)
            {
                if (refCounts.TryGetValue(word, out int count) && count > 0)
                {
                    clippedMatches++;
                    refCounts[word] = count - 1;
                }
            }

            double unigramPrecision = (double)clippedMatches / candTokens.Length;
            double brevityPenalty = candTokens.Length >= refTokens.Length
                ? 1.0
                : Math.Exp(1.0 - ((double)refTokens.Length / candTokens.Length));

            double bleu = brevityPenalty * unigramPrecision;

            return (bleu, rougeL);
        }

        private int ComputeLCSTokens(string[] x, string[] y)
        {
            int m = x.Length;
            int n = y.Length;
            int[,] dp = new int[m + 1, n + 1];

            for (int i = 1; i <= m; i++)
            {
                for (int j = 1; j <= n; j++)
                {
                    if (x[i - 1] == y[j - 1])
                        dp[i, j] = dp[i - 1, j - 1] + 1;
                    else
                        dp[i, j] = Math.Max(dp[i - 1, j], dp[i, j - 1]);
                }
            }
            return dp[m, n];
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _vectorInitLock.Dispose();
            _vectorSearchService.Dispose();
            _localQwenService.Dispose();
        }
    }
}