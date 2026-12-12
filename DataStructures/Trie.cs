using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using TeencodeTranslator.Models;

namespace TeencodeTranslator.DataStructures
{
    internal class Trie
    {
        private readonly TrieNode _root;

        // Tự động ghi nhận số từ tối đa của cụm từ trong DB (VD: "xu cà na" = 3)
        // giúp Tầng 1 quét N-gram động mà không cần hardcode độ dài cụm từ.
        public int MaxPhraseWordCount { get; private set; } = 1;

        public Trie()
        {
            _root = new TrieNode();
        }

        // [LƯU ĐỒ: Giai đoạn Tiền khởi tạo (Pre-computation)]
        // Nạp từ điển vào cây Trie trong RAM với độ phức tạp O(L)
        public void Insert(DictionaryItem item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Slang))
                return;

            string word = NormalizeKey(item.Slang);
            int wordCount = word.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (wordCount > MaxPhraseWordCount)
            {
                MaxPhraseWordCount = wordCount;
            }

            var current = _root;
            foreach (var ch in word)
            {
                if (!current.Children.ContainsKey(ch))
                {
                    current.Children[ch] = new TrieNode();
                }
                current = current.Children[ch];
            }

            current.IsEndOfWord = true;

            // Tránh ghi đè mất ngữ cảnh nếu DB có bản ghi trùng lặp
            if (current.DictItem == null ||
                (string.IsNullOrWhiteSpace(current.DictItem.DefinitionContext) &&
                 !string.IsNullOrWhiteSpace(item.DefinitionContext)))
            {
                current.DictItem = item;
            }
        }

        // [LƯU ĐỒ: Khối "Retrieve candidate words from Teencode Trie for S" - Tra cứu khớp chính xác]
        public DictionaryItem? Search(string word)
        {
            if (string.IsNullOrWhiteSpace(word))
                return null;

            string cleanKey = NormalizeKey(word);
            var current = _root;

            foreach (var ch in cleanKey)
            {
                if (!current.Children.ContainsKey(ch))
                {
                    // [LƯU ĐỒ: Không khớp -> Trở thành "Unmatched tokens U"]
                    return null;
                }
                current = current.Children[ch];
            }

            return current.IsEndOfWord ? current.DictItem : null;
        }

        // [LƯU ĐỒ: Sinh tập "Candidate words C" trực tiếp từ nhánh của Cây Trie cho "Unmatched tokens U"]
        public List<DictionaryItem> RetrieveCandidateWords(string unmatchedToken, int maxLengthDiff = 1)
        {
            var candidates = new List<DictionaryItem>();
            if (string.IsNullOrWhiteSpace(unmatchedToken))
                return candidates;

            string cleanToken = NormalizeKey(unmatchedToken);
            char firstChar = cleanToken[0];

            if (!_root.Children.TryGetValue(firstChar, out TrieNode? startNode))
            {
                return candidates;
            }

            bool isSingleWord = !cleanToken.Contains(' ');
            CollectCandidatesDFS(startNode, cleanToken.Length, 1, maxLengthDiff, isSingleWord, candidates);
            return candidates;
        }

        private void CollectCandidatesDFS(
            TrieNode currentNode,
            int targetLength,
            int currentDepth,
            int maxLengthDiff,
            bool skipMultiWordPhrases,
            List<DictionaryItem> candidates)
        {
            if (currentDepth > targetLength + maxLengthDiff)
                return;

            if (currentNode.IsEndOfWord &&
                currentNode.DictItem != null &&
                Math.Abs(currentDepth - targetLength) <= maxLengthDiff)
            {
                candidates.Add(currentNode.DictItem);
            }

            foreach (var kvp in currentNode.Children)
            {
                // Không duyệt sang các cụm nhiều từ khi đang fuzzy-match một token đơn lẻ
                if (skipMultiWordPhrases && kvp.Key == ' ')
                    continue;

                CollectCandidatesDFS(kvp.Value, targetLength, currentDepth + 1, maxLengthDiff, skipMultiWordPhrases, candidates);
            }
        }

        private static string NormalizeKey(string text)
        {
            return Regex.Replace(text.Trim().ToLower(), @"\s+", " ");
        }
    }
} 