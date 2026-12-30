using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AudioCppDesktop.Models;

/// <summary>
/// 统计表格行视图模型的公共基类：提供属性变更通知的通用 SetField 实现。
/// </summary>
public abstract class ObservableRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}
