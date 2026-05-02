using System.ComponentModel;

namespace CA_Totem.App.Reader
{
    public class SL01_Parameter : INotifyPropertyChanged
    {
        public int Index { get; set; }
        public string Name { get; set; } = string.Empty;
        public int MinValue { get; set; }
        public int MaxValue { get; set; }
        public int DefaultValue { get; set; }
        public bool IsReadOnly { get; set; }

        public int OriginalValue { get; set; }

        private int _value;
        public int Value
        {
            get => _value;
            set
            {
                if (_value != value)
                {
                    _value = value;
                    OnPropertyChanged(nameof(Value));
                    OnPropertyChanged(nameof(NameDisplay));
                    OnPropertyChanged(nameof(IsOutOfRange));
                }
            }
        }

        public bool IsOutOfRange => Value < MinValue || Value > MaxValue;

        public string NameDisplay => Value != OriginalValue ? $"{Name} *" : Name;

        public string RangeInfo => $"({MinValue}, {MaxValue}, {DefaultValue}, {(IsReadOnly ? "RO" : "RW")})";

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
