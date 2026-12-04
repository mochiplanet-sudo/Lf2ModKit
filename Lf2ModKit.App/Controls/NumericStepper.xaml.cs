using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Lf2ModKit.App.Controls;

public partial class NumericStepper : UserControl
{
    public static readonly RoutedEvent ValueChangedEvent = EventManager.RegisterRoutedEvent(
        nameof(ValueChanged),
        RoutingStrategy.Bubble,
        typeof(RoutedPropertyChangedEventHandler<int>),
        typeof(NumericStepper));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(int),
        typeof(NumericStepper),
        new FrameworkPropertyMetadata(
            0,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnValuePropertyChanged,
            CoerceValue));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum),
        typeof(int),
        typeof(NumericStepper),
        new PropertyMetadata(int.MinValue, OnRangePropertyChanged));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum),
        typeof(int),
        typeof(NumericStepper),
        new PropertyMetadata(int.MaxValue, OnRangePropertyChanged));

    public static readonly DependencyProperty StepProperty = DependencyProperty.Register(
        nameof(Step),
        typeof(int),
        typeof(NumericStepper),
        new PropertyMetadata(1, null, CoerceStep));

    private bool _isUpdatingText;
    private bool _isSyncingFromText;

    public NumericStepper()
    {
        InitializeComponent();
        SyncTextFromValue();
        UpdateButtonStates();
        IsEnabledChanged += (_, _) => UpdateButtonStates();
    }

    public event RoutedPropertyChangedEventHandler<int> ValueChanged
    {
        add => AddHandler(ValueChangedEvent, value);
        remove => RemoveHandler(ValueChangedEvent, value);
    }

    public int Value
    {
        get => (int)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public int Minimum
    {
        get => (int)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public int Maximum
    {
        get => (int)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public int Step
    {
        get => (int)GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }

    private static object CoerceValue(DependencyObject d, object baseValue)
    {
        var control = (NumericStepper)d;
        int min = control.Minimum;
        int max = Math.Max(min, control.Maximum);
        return Math.Clamp((int)baseValue, min, max);
    }

    private static object CoerceStep(DependencyObject d, object baseValue) =>
        Math.Max(1, (int)baseValue);

    private static void OnRangePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (NumericStepper)d;
        control.CoerceValue(ValueProperty);
        control.UpdateButtonStates();
    }

    private static void OnValuePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (NumericStepper)d;
        if (!control._isSyncingFromText)
            control.SyncTextFromValue();

        control.UpdateButtonStates();
        control.RaiseEvent(new RoutedPropertyChangedEventArgs<int>(
            (int)e.OldValue,
            (int)e.NewValue,
            ValueChangedEvent));
    }

    private void SyncTextFromValue()
    {
        if (ValueTextBox is null)
            return;

        _isUpdatingText = true;
        try
        {
            ValueTextBox.Text = Value.ToString();
        }
        finally
        {
            _isUpdatingText = false;
        }
    }

    private void UpdateButtonStates()
    {
        if (DecrementButton is null || IncrementButton is null)
            return;

        bool parentEnabled = IsEnabled;
        int max = Math.Max(Minimum, Maximum);
        DecrementButton.IsEnabled = parentEnabled && Value > Minimum;
        IncrementButton.IsEnabled = parentEnabled && Value < max;
    }

    private void StepBy(int delta)
    {
        int current = int.TryParse(ValueTextBox.Text.Trim(), out int parsed) ? parsed : Value;
        int max = Math.Max(Minimum, Maximum);
        long next = Math.Clamp((long)current + delta, Minimum, max);
        Value = (int)next;
        SyncTextFromValue();
    }

    private void CommitText()
    {
        if (int.TryParse(ValueTextBox.Text.Trim(), out int parsed))
        {
            int max = Math.Max(Minimum, Maximum);
            int clamped = Math.Clamp(parsed, Minimum, max);
            if (clamped != Value)
                Value = clamped;
        }

        SyncTextFromValue();
    }

    private void OnDecrementClick(object sender, RoutedEventArgs e) => StepBy(-Step);

    private void OnIncrementClick(object sender, RoutedEventArgs e) => StepBy(Step);

    private void OnTextBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingText)
            return;

        if (int.TryParse(ValueTextBox.Text.Trim(), out int parsed))
        {
            int max = Math.Max(Minimum, Maximum);
            if (parsed >= Minimum && parsed <= max && parsed != Value)
            {
                _isSyncingFromText = true;
                try
                {
                    Value = parsed;
                }
                finally
                {
                    _isSyncingFromText = false;
                }
            }
        }
    }

    private void OnTextBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Up:
                StepBy(Step);
                ValueTextBox.SelectAll();
                e.Handled = true;
                break;

            case Key.Down:
                StepBy(-Step);
                ValueTextBox.SelectAll();
                e.Handled = true;
                break;

            case Key.Enter:
                CommitText();
                ValueTextBox.SelectAll();
                e.Handled = true;
                break;

            case Key.Escape:
                SyncTextFromValue();
                ValueTextBox.SelectAll();
                e.Handled = true;
                break;
        }
    }

    private void OnTextBoxLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        CommitText();

    private void OnTextBoxPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!ValueTextBox.IsKeyboardFocusWithin || e.Delta == 0)
            return;

        StepBy(e.Delta > 0 ? Step : -Step);
        ValueTextBox.SelectAll();
        e.Handled = true;
    }
}