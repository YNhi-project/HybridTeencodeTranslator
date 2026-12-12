using System.Collections.Generic;
using TeencodeTranslator.Models;

namespace TeencodeTranslator.DataStructures
{
    internal class TrieNode
    {
        // Cấu trúc phân nhánh của cây: Mỗi node chứa các node con tương ứng với ký tự tiếp theo
        public Dictionary<char, TrieNode> Children { get; set; } = new Dictionary<char, TrieNode>();

        // [LƯU ĐỒ: Nền tảng để tạo ra "Candidate words C"]
        // Xác nhận đường đi từ gốc đến node hiện tại tạo thành một từ/cụm từ hoàn chỉnh trong từ điển.
        public bool IsEndOfWord { get; set; }

        // [LƯU ĐỒ: Dữ liệu đầu vào cho khối "Is context disambiguation required?" và RAG]
        // Lưu trực tiếp bản ghi DictionaryItem (nghĩa chuẩn, ngữ cảnh nghĩa đen/lóng và vector embedding)
        // tại nút lá để truy xuất tức thì trong RAM, không cần query lại SQL Server.
        public DictionaryItem? DictItem { get; set; }
    }
} 