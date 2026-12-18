using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using LocalMimu.Models;
using MimuGui.Design;
using MimuGui.ViewModels;

namespace MimuGui.Views;

public class MessageConvertor : IValueConverter
{
    private readonly MainWindowViewModel _vm;

    public MessageConvertor(MainWindowViewModel vm)
    {
        _vm = vm;
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is Guid senderid)
        {
            return senderid == _vm.MyId ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
        return BindingNotification.UnsetValue;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

public class BubbleColorConverter : IValueConverter
{
    private readonly MainWindowViewModel _vm;

    public BubbleColorConverter(MainWindowViewModel vm)
    {
        _vm = vm;
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is Guid senderId && senderId == _vm.MyId)
        {
            return Palette.Primary;
        }
        return Palette.SurfaceContainer;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

public class TimeConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is DateTime time)
        {
            return shTools.FormatTime(time);
        }
        return value;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class BubbleRadiusConvertor : IValueConverter
{
    private readonly MainWindowViewModel _vm;

    public BubbleRadiusConvertor(MainWindowViewModel vm)
    {
        _vm = vm;
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is Guid id && id == _vm.MyId)
        {
            return new Avalonia.CornerRadius(10, 10, 3, 10);
        }
        return new Avalonia.CornerRadius(10, 10, 10, 3);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class AuthorVisibilityConverter : IValueConverter
{
    private readonly MainWindowViewModel _vm;

    public AuthorVisibilityConverter(MainWindowViewModel vm)
    {
        _vm = vm;
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return _vm.SelectedGroup != null && value is Guid id && id != _vm.MyId;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class LastMessageTimeConverter : IMultiValueConverter
{
    private readonly MainWindowViewModel _vm;

    public LastMessageTimeConverter(MainWindowViewModel vm)
    {
        _vm = vm;
    }

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count > 0 && values[0] is Guid id && _vm.GetLastMessageInfo(id) is { } info)
        {
            return info.Time.Date == DateTime.Now.Date ? shTools.FormatTime(info.Time) : info.Time.ToString("dd.MM");
        }
        return "";
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class LastMessageTickConverter : IMultiValueConverter
{
    private readonly MainWindowViewModel _vm;

    public LastMessageTickConverter(MainWindowViewModel vm)
    {
        _vm = vm;
    }

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count > 0 && values[0] is Guid id && _vm.GetLastMessageInfo(id) is { } info && info.IsOwn)
        {
            return info.Status == MessageStatus.Delivered || info.Status == MessageStatus.Read ? Icons.DoneAll : Icons.Check;
        }
        return null;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class StatusIconConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is MessageStatus status)
        {
            if (status == MessageStatus.Sent || status == MessageStatus.Pending) return Icons.Check;
            if (status == MessageStatus.Delivered || status == MessageStatus.Read) return Icons.DoneAll;
        }
        return null;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}
