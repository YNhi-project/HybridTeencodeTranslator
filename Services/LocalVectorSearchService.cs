using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using LLama;
using LLama.Common;
using LLama.Native;
using TeencodeTranslator.Data;
using TeencodeTranslator.Models;

namespace TeencodeTranslator.Services
{
    internal class LocalVectorSearchService : IDisposable
    {
        private LLamaWeights? _embedModel;
        private LLamaEmbedder? _embedder;
        private bool _isInitialized = false;

        // Vùng bất định (Uncertainty Margin): chỉ rẽ nhánh NO khi nghĩa đen vượt trội hơn >= 0.07
        private const double DisambiguationMargin = -0.07;

        public LocalVectorSearchService()
        {
            InitializeEmbedder();
        }

        private void InitializeEmbedder()
        {
            if (_isInitialized) return;

            try
            {
                string embedModelPath = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory,
                    "MLModels",
                    "bge-m3-Q4_K_M.gguf");

                if (!File.Exists(embedModelPath))
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"[Cảnh báo Vector Search]: Chưa tìm thấy model embedding tại: {embedModelPath}");
                    return;
                }

                var parameters = new ModelParams(embedModelPath)
                {
                    ContextSize = 512,
                    GpuLayerCount = 0,
                    Embeddings = true,
                    PoolingType = LLamaPoolingType.Unspecified
                };

                _embedModel = LLamaWeights.LoadFromFile(parameters);
                _embedder = new LLamaEmbedder(_embedModel, parameters);
                _isInitialized = true;
                System.Diagnostics.Debug.WriteLine("[Vector Search] Nạp model BGE-M3 Embedding Local thành công!");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Lỗi khởi tạo Vector Search]: {ex}");
                _isInitialized = false;
            }
        }

        /// <summary>
        /// Đọc các cụm đa-vector (Multi-Vector) đã lưu sẵn dạng JSON từ SQL Server lên RAM.
        /// Nếu gặp định dạng cache cũ (1 vector đơn float[]), tự động bỏ qua để app tính lại sang dạng đa-vector.
        /// </summary>
        public void LoadCachedVectorsFromDatabase(List<DictionaryItem> items)
        {
            foreach (var item in items)
            {
                item.LiteralVectors = TryDeserializeVectorList(item.LiteralEmbeddingJson);
                item.SlangVectors = TryDeserializeVectorList(item.SlangEmbeddingJson);
            }
        }

        private static List<float[]>? TryDeserializeVectorList(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                var vectors = JsonSerializer.Deserialize<List<float[]>>(json);
                return (vectors != null && vectors.Count > 0) ? vectors : null;
            }
            catch (JsonException)
            {
                // Cache cũ đang ở dạng float[] đơn -> trả về null để EnsureEmbeddingsComputedAsync tự nâng cấp
                return null;
            }
        }

        /// <summary>
        /// Tự động tính Multi-Vector offline cho các từ đa nghĩa chưa có (hoặc còn ở định dạng cache cũ),
        /// sau đó lưu lại vào SQL Server.
        /// </summary>
        public async Task EnsureEmbeddingsComputedAsync(List<DictionaryItem> items)
        {
            if (!_isInitialized || _embedder == null)
                return;

            var itemsNeedingEmbed = items
                .Where(x => x.HasDualContext &&
                            (x.LiteralVectors == null || x.LiteralVectors.Count == 0 ||
                             x.SlangVectors == null || x.SlangVectors.Count == 0))
                .ToList();

            if (itemsNeedingEmbed.Count == 0)
                return;

            using (var dbContext = new AppDbContext())
            {
                foreach (var item in itemsNeedingEmbed)
                {
                    item.LiteralVectors = await ComputeMultiEmbeddingsAsync(item.Slang, item.LiteralContext!);
                    item.SlangVectors = await ComputeMultiEmbeddingsAsync(item.Slang, item.SlangContext!);

                    var dbItem = dbContext.DictionaryItems.Find(item.Id);
                    if (dbItem != null)
                    {
                        dbItem.LiteralEmbeddingJson = JsonSerializer.Serialize(item.LiteralVectors);
                        dbItem.SlangEmbeddingJson = JsonSerializer.Serialize(item.SlangVectors);
                    }
                }

                await dbContext.SaveChangesAsync();
                System.Diagnostics.Debug.WriteLine(
                    $"[Vector Search] Đã tính và lưu cache Multi-Vector BGE-M3 cho {itemsNeedingEmbed.Count} từ đa nghĩa vào SQL Server.");
            }
        }

        /// <summary>
        /// Tách chuỗi ngữ cảnh theo dấu phẩy/chấm phẩy thành các cụm ngữ nghĩa con để chống loãng vector (Vector Dilution).
        /// </summary>
        private async Task<List<float[]>> ComputeMultiEmbeddingsAsync(string slang, string contextText)
        {
            var segments = contextText
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToList();

            if (segments.Count == 0)
            {
                segments.Add(contextText.Trim());
            }

            var vectors = new List<float[]>(segments.Count);
            foreach (var seg in segments)
            {
                // Nếu cụm con chưa chứa từ khóa gốc thì gắn thêm tiền tố từ khóa để giữ neo ngữ nghĩa
                string textToEmbed = seg.Contains(slang, StringComparison.OrdinalIgnoreCase)
                    ? seg
                    : $"{slang}: {seg}";

                vectors.Add(await ComputeEmbeddingAsync(textToEmbed));
            }

            return vectors;
        }

        // [LƯU ĐỒ: Khối hình thoi "Is context disambiguation required?"]
        // Áp dụng Multi-Vector Max-Pooling: lấy cực đại Cosine Similarity trên từng tập vector nghĩa đen / nghĩa lóng
        public async Task<List<RagDisambiguationCandidate>> FilterCandidatesRequiringDisambiguationAsync(
            string ruleNormalizedSentence,
            List<RagDisambiguationCandidate> dualContextCandidates)
        {
            var selectedForRag = new List<RagDisambiguationCandidate>();

            if (dualContextCandidates == null || dualContextCandidates.Count == 0)
                return selectedForRag;

            if (!_isInitialized || _embedder == null)
                return dualContextCandidates;

            float[] sentenceVector = await ComputeEmbeddingAsync(ruleNormalizedSentence);

            foreach (var candidate in dualContextCandidates)
            {
                if (candidate.Item.LiteralVectors == null || candidate.Item.LiteralVectors.Count == 0 ||
                    candidate.Item.SlangVectors == null || candidate.Item.SlangVectors.Count == 0)
                {
                    selectedForRag.Add(candidate);
                    continue;
                }

                candidate.LiteralScore = candidate.Item.LiteralVectors.Max(v => CosineSimilarity(sentenceVector, v));
                candidate.SlangScore = candidate.Item.SlangVectors.Max(v => CosineSimilarity(sentenceVector, v));

                System.Diagnostics.Debug.WriteLine(
                    $"[Vector Gate - MultiMax] Từ '{candidate.Item.Slang}' | Sim(Nghĩa đen)={candidate.LiteralScore:F4} | Sim(Nghĩa lóng)={candidate.SlangScore:F4}");

                if ((candidate.SlangScore - candidate.LiteralScore) >= DisambiguationMargin)
                {
                    selectedForRag.Add(candidate);
                }
            }

            return selectedForRag;
        }

        private async Task<float[]> ComputeEmbeddingAsync(string text)
        {
            var embeddings = await _embedder!.GetEmbeddings(text);
            return embeddings[0];
        }

        private static double CosineSimilarity(float[] v1, float[] v2)
        {
            if (v1.Length != v2.Length || v1.Length == 0)
                return 0.0;

            double dot = 0.0, norm1 = 0.0, norm2 = 0.0;
            for (int i = 0; i < v1.Length; i++)
            {
                dot += v1[i] * v2[i];
                norm1 += v1[i] * v1[i];
                norm2 += v2[i] * v2[i];
            }

            double denom = Math.Sqrt(norm1) * Math.Sqrt(norm2);
            return denom == 0.0 ? 0.0 : dot / denom;
        }

        public void Dispose()
        {
            _embedder?.Dispose();
            _embedModel?.Dispose();
        }
    }
}