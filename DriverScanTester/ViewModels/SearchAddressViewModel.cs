using System.Windows.Input;
using System.Windows;
using DriverScanTester.Utils;

namespace DriverScanTester.ViewModels
{
    public class SearchAddressViewModel : BaseViewModel
    {
        private readonly MainViewModel _mainViewModel;

        public bool IsByte
        {
            get => _mainViewModel.IsByte;
            set { _mainViewModel.IsByte = value; OnPropertyChanged(); }
        }

        public bool IsShort
        {
            get => _mainViewModel.IsShort;
            set { _mainViewModel.IsShort = value; OnPropertyChanged(); }
        }

        public bool IsCLong
        {
            get => _mainViewModel.IsCLong;
            set { _mainViewModel.IsCLong = value; OnPropertyChanged(); }
        }

        public bool IsLong
        {
            get => _mainViewModel.IsLong;
            set { _mainViewModel.IsLong = value; OnPropertyChanged(); }
        }

        public ICommand FirstScanCommand => _mainViewModel.FirstScanCommand;
        public ICommand IncreasedCommand => _mainViewModel.IncreasedCommand;
        public ICommand DecreasedCommand => _mainViewModel.DecreasedCommand;
        public ICommand SameAsOriginalCommand => _mainViewModel.SameAsOriginalCommand;
        public ICommand NotChangedCommand => _mainViewModel.NotChangedCommand;
        public ICommand ChangedCommand => _mainViewModel.ChangedCommand;
        public ICommand ShowMatchesCommand => _mainViewModel.ShowMatchesCommand;

        public ICommand CloseMatchesCommand { get; }

        public SearchAddressViewModel(MainViewModel mainViewModel)
        {
            _mainViewModel = mainViewModel;
            _mainViewModel.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(IsByte) || e.PropertyName == nameof(IsShort) || 
                    e.PropertyName == nameof(IsCLong) || e.PropertyName == nameof(IsLong))
                {
                    OnPropertyChanged(e.PropertyName);
                }
            };
            CloseMatchesCommand = new RelayCommand(_ => CloseMatches());
        }

        private void CloseMatches()
        {
            foreach (Window window in System.Windows.Application.Current.Windows)
            {
                if (window.Title.StartsWith("Scan Results"))
                {
                    window.Close();
                    break;
                }
            }
        }

    }
}
