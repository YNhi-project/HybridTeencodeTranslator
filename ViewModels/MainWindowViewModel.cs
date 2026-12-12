using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TeencodeTranslator.Services;

namespace TeencodeTranslator.ViewModels
{
    public partial class MainWindowViewModel : ViewModelBase
    {
        private readonly HybridTranslationService? _translationService;

        private string _inputText = string.Empty;
        public string InputText
        {
            get => _inputText;
            set
            {
                // Cập nhật giá trị và thông báo cho nút bấm kiểm tra lại trạng thái CanExecute
                if (SetProperty(ref _inputText, value))
                {
                    TranslateCommand.NotifyCanExecuteChanged();
                }
            }
        }

        private string _outputText = string.Empty;
        public string OutputText
        {
            get => _outputText;
            set => SetProperty(ref _outputText, value);
        }

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                // Khi đổi trạng thái Loading, báo cho nút bấm vô hiệu hóa/kích hoạt
                if (SetProperty(ref _isBusy, value))
                {
                    TranslateCommand.NotifyCanExecuteChanged();
                }
            }
        }

        // Khai báo Command bất đồng bộ theo chuẩn CommunityToolkit
        public IAsyncRelayCommand TranslateCommand { get; }

        public MainWindowViewModel()
        {
            // Bỏ qua việc nạp SQL/AI khi mở chế độ xem trước giao diện (Avalonia Previewer)
            if (!Design.IsDesignMode)
            {
                // Dùng Singleton Instance để đảm bảo Trie, Embedding và Qwen chỉ nạp ĐÚNG 1 LẦN
                _translationService = HybridTranslationService.Instance;
            }

            // Gắn hàm xử lý (ExecuteTranslationAsync) và điều kiện cho phép bấm nút (CanTranslate)
            TranslateCommand = new AsyncRelayCommand(ExecuteTranslationAsync, CanTranslate);
        }

        // Điều kiện kích hoạt nút "CHUẨN HÓA CÂU": Có chữ trong ô nhập VÀ không đang bận xử lý AI
        private bool CanTranslate()
        {
            return !string.IsNullOrWhiteSpace(InputText) && !IsBusy;
        }

        private async Task ExecuteTranslationAsync()
        {
            if (_translationService == null)
                return;

            // Bật trạng thái Loading để khóa giao diện
            IsBusy = true;
            OutputText = "Đang chuẩn hóa tiếng Việt (Trie + Vector Search + Qwen RAG)... Vui lòng đợi...";

            try
            {
                // Gọi phương thức xử lý chuẩn hóa Tiếng Việt
                string normalizedVi = await _translationService.ProcessSentenceAsync(InputText);

                // Hiển thị kết quả lên ô Output
                OutputText = normalizedVi;
            }
            catch (Exception ex)
            {
                OutputText = $"[Lỗi hệ thống]: {ex.Message}";
            }
            finally
            {
                // Tắt trạng thái Loading
                IsBusy = false;
            }
        }
    }
} 