using Avalonia.Controls;
using TeencodeTranslator.ViewModels;

namespace TeencodeTranslator.Views
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
            DataContext = new MainWindowViewModel(); // Gắn chặt ViewModel vào View
        }
    }
} 