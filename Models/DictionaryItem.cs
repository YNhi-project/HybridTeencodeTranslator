using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace TeencodeTranslator.Models
{
    [Table("DictionaryItems")]
    internal class DictionaryItem
    {
        [Key]
        public int Id { get; set; }
        public string Slang { get; set; } = string.Empty;
        public string StandardMeaning { get; set; } = string.Empty;
        public string? EnglishTranslation { get; set; }
        public string? DefinitionContext { get; set; }
        public string? LiteralContext { get; set; }
        public string? SlangContext { get; set; }
        public string? LiteralEmbeddingJson { get; set; }
        public string? SlangEmbeddingJson { get; set; }
        [NotMapped]
        public List<float[]>? LiteralVectors { get; set; }
        [NotMapped]
        public List<float[]>? SlangVectors { get; set; }
        [NotMapped]
        public bool HasDualContext =>
            !string.IsNullOrWhiteSpace(LiteralContext) &&
            !string.IsNullOrWhiteSpace(SlangContext);
    }
} 