using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore; 
using TeencodeTranslator.Models;     

namespace TeencodeTranslator.Data
{
    internal class AppDbContext : DbContext
    {
        // Khai báo bảng DictionaryItems để LINQ có thể truy vấn
        public DbSet<DictionaryItem> DictionaryItems { get; set; }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            // Thiết lập chuỗi kết nối tới SQL Server
            if (!optionsBuilder.IsConfigured)
            {
                optionsBuilder.UseSqlServer("Server=YNHI\\SQLEXPRESS01;Database=TeencodeDB;Trusted_Connection=True;TrustServerCertificate=True;");
            }
        }
    }
}