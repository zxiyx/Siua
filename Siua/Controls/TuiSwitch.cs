using System;
using Avalonia.Controls.Primitives;

namespace Siua.Controls;

/// <summary>Travelto 风格胶囊开关控件。</summary>
public class TuiSwitch : ToggleButton
{
    protected override Type StyleKeyOverride => typeof(TuiSwitch);
}
