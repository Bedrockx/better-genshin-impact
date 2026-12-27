using Microsoft.Xaml.Behaviors;
using System;
using System.Windows;
using System.Windows.Threading;
using Wpf.Ui.Controls;

namespace BetterGenshinImpact.View.Behavior;

/// <summary>失焦后用实际绑定值回显，避免清空或重复输入越界值时显示与配置不一致。</summary>
public sealed class NumberBoxBindingRefreshBehavior : Behavior<NumberBox>
{
    protected override void OnAttached()
    {
        base.OnAttached();
        AssociatedObject.LostFocus += OnLostFocus;
    }

    protected override void OnDetaching()
    {
        AssociatedObject.LostFocus -= OnLostFocus;
        base.OnDetaching();
    }

    private void OnLostFocus(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource))
        {
            return;
        }

        // WPF-UI 在派发 LostFocus 后才校验文本；同步回填会覆盖尚未提交的有效输入。
        AssociatedObject.Dispatcher.InvokeAsync(RefreshText, DispatcherPriority.DataBind);
    }

    private void RefreshText()
    {
        if (AssociatedObject is not { IsFocused: false } box)
        {
            return;
        }

        box.GetBindingExpression(NumberBox.ValueProperty)?.UpdateTarget();
        if (box.Value is double value && box.NumberFormatter is { } formatter)
        {
            box.SetCurrentValue(NumberBox.TextProperty, formatter.FormatDouble(Math.Round(value, box.MaxDecimalPlaces)));
        }
    }
}
