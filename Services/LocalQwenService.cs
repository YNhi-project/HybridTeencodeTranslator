using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using LLama;
using LLama.Common;
using LLama.Sampling;

namespace TeencodeTranslator.Services
{
    internal class LocalQwenService : IDisposable
    {
        private LLamaWeights? _model;
        private StatelessExecutor? _executor;
        private bool _isInitialized = false;

        public LocalQwenService()
        {
            InitializeModel();
        }

        // [LƯU ĐỒ: Giai đoạn khởi tạo - Chuẩn bị trọng số Qwen Local]
        public void InitializeModel()
        {
            if (_isInitialized) return;

            try
            {
                string modelPath = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory,
                    "MLModels",
                    "qwen2.5-1.5b-instruct-q4_k_m.gguf");

                if (!File.Exists(modelPath))
                {
                    System.Diagnostics.Debug.WriteLine($"[Lỗi Local AI]: Không tìm thấy mô hình tại: {modelPath}");
                    return;
                }

                var parameters = new ModelParams(modelPath)
                {
                    ContextSize = 1024,
                    GpuLayerCount = 0 // LLamaSharp.Backend.Cpu
                };

                _model = LLamaWeights.LoadFromFile(parameters);
                _executor = new StatelessExecutor(_model, parameters);
                _isInitialized = true;
                System.Diagnostics.Debug.WriteLine("[Local AI] Nạp mô hình Qwen 2.5 1.5B thành công!");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Lỗi khởi tạo Local AI]: {ex.Message}");
                _isInitialized = false;
            }
        }

        // [LƯU ĐỒ: Khối "Execute Seq2Seq/LLM inference with context" -> "Context-disambiguated sentence"]
        // Nhận danh sách ứng viên đã được Vector Search lọc và xác thực ngữ cảnh bằng RAG (A/B)
        public async Task<Dictionary<int, (bool IsSlang, string Replacement)>> DisambiguateWithRagAsync(
            string fullSentence,
            List<RagDisambiguationCandidate> ragTargets)
        {
            var results = new Dictionary<int, (bool IsSlang, string Replacement)>();

            if (!_isInitialized || _executor == null || ragTargets == null || ragTargets.Count == 0)
                return results;

            foreach (var target in ragTargets)
            {
                bool isSlang = await ClassifySingleTargetWithRagAsync(fullSentence, target);
                string primaryMeaning = ExtractPrimaryMeaning(target.Item.StandardMeaning);

                results[target.TokenIndex] = (
                    IsSlang: isSlang,
                    Replacement: isSlang ? primaryMeaning : target.Item.Slang
                );
            }

            return results;
        }

        /// <summary>
        /// Dùng RAG bơm động Nghĩa A (LiteralContext) và Nghĩa B (SlangContext) từ DB vào Qwen 1.5B.
        /// Chỉ sinh tối đa 3 token (A hoặc B) để đạt tốc độ cao nhất và độ ổn định tối đa trên CPU.
        /// </summary>
        private async Task<bool> ClassifySingleTargetWithRagAsync(
            string fullSentence,
            RagDisambiguationCandidate target)
        {
            string slangWord = target.Item.Slang;
            string literalCtx = target.Item.LiteralContext ?? $"nghĩa gốc thông thường của từ '{slangWord}'";
            string slangCtx = target.Item.SlangContext ?? target.Item.DefinitionContext ?? target.Item.StandardMeaning;

            // Hoàn toàn không hardcode ví dụ từ vựng cụ thể trong system prompt
            string prompt =
                "<|im_start|>system\n" +
                "Bạn là hệ thống phân loại ngữ cảnh tiếng Việt. " +
                "Dựa vào toàn bộ câu văn và 2 định nghĩa A, B được cung cấp, hãy chọn đúng nghĩa phù hợp nhất của từ cần xét.\n" +
                "Chỉ trả lời đúng 1 chữ cái duy nhất: A hoặc B. Không giải thích.<|im_end|>\n" +
                "<|im_start|>user\n" +
                $"Câu văn: \"{fullSentence}\"\n" +
                $"Từ cần xét: \"{slangWord}\"\n" +
                $"A (Nghĩa gốc / nghĩa đen / từ ghép thông thường): {literalCtx}\n" +
                $"B (Nghĩa lóng / teencode = \"{target.Item.StandardMeaning}\"): {slangCtx}\n" +
                "Đáp án (A hoặc B):<|im_end|>\n" +
                "<|im_start|>assistant\n";

            var inferenceParams = new InferenceParams
            {
                MaxTokens = 3,
                AntiPrompts = new List<string> { "<|im_end|>", "\n" },
                SamplingPipeline = new DefaultSamplingPipeline
                {
                    Temperature = 0.0f // Greedy decoding để kết quả nhất quán 100%
                }
            };

            string rawAnswer = string.Empty;

            try
            {
                await Task.Run(async () =>
                {
                    await foreach (var token in _executor!.InferAsync(prompt, inferenceParams))
                    {
                        rawAnswer += token;
                    }
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Lỗi suy luận Qwen RAG cho '{slangWord}']: {ex.Message}");
                // Nếu lỗi suy luận, mặc định an toàn là giữ nguyên từ gốc (không ép dịch sai)
                return false;
            }

            string clean = rawAnswer.Replace("<|im_end|>", "").Trim().ToUpperInvariant();
            System.Diagnostics.Debug.WriteLine(
                $"[Qwen RAG] Từ '{slangWord}' | Vector(Lit={target.LiteralScore:F3}, Slang={target.SlangScore:F3}) -> Qwen chọn: {clean}");

            // Chỉ xác nhận là từ lóng khi Qwen chọn rõ ràng B
            return clean.StartsWith("B");
        }

        private static string ExtractPrimaryMeaning(string standardMeaning)
        {
            if (string.IsNullOrWhiteSpace(standardMeaning))
                return string.Empty;

            var parts = standardMeaning.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[0].Trim() : standardMeaning.Trim();
        }

        public void Dispose()
        {
            _model?.Dispose();
        }
    }
} 