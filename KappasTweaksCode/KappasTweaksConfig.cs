using System.Globalization;
using System.Reflection;
using BaseLib.Config;
using BaseLib.Config.UI;
using BaseLib.Extensions;
using Godot;

namespace KappasTweaks.KappasTweaksCode;

// One page for every mod registered with ContentToggles; rows come from the folders, not from this file.
internal sealed class KappasTweaksConfig : SimpleModConfig
{
    [ConfigHideInUI]
    public static string Disabled { get; set; } = "";

    public override bool VisibleInModList() => true;

    public override void SetupConfigUI(Control optionContainer)
    {
        optionContainer.AddChild(CreateSectionHeader("RestartNote"));
        optionContainer.AddChild(CreateRawLabelControl(ContentToggles.VanillaStatus, 24));
        foreach (ContentToggles.ToggledMod mod in ContentToggles.Mods)
        {
            if (ContentToggles.Mods.Count > 1)
                optionContainer.AddChild(CreateSectionHeader(mod.Name));
            bool first = true;
            foreach (string category in mod.Categories.OrderBy(mod.Label))
            {
                if (!first)
                    optionContainer.AddChild(CreateDividerControl());
                first = false;
                ToggleProperty toggle = new(mod.Key(category));
                NConfigTickbox tickbox = CreateRawTickboxControl(toggle);
                tickbox.ClearFocusNeighbors();
                NConfigOptionRow row = new(ModPrefix, toggle.Name, CreateRawLabelControl(mod.Label(category), 28), tickbox);
                optionContainer.AddChild(row);
                row.Owner = optionContainer;
            }
        }
        AddRestoreDefaultsButton(optionContainer);
        SetupFocusNeighbors(optionContainer);
    }

    // BaseLib's tickbox binds to a static bool property; this one fronts a single toggle key instead.
    private sealed class ToggleProperty(string key) : PropertyInfo
    {
        public override string Name { get; } = key.Replace('.', '_');
        public override Type PropertyType => typeof(bool);
        public override Type? DeclaringType => typeof(KappasTweaksConfig);
        public override Type? ReflectedType => typeof(KappasTweaksConfig);
        public override PropertyAttributes Attributes => PropertyAttributes.None;
        public override bool CanRead => true;
        public override bool CanWrite => true;

        public override object GetValue(object? obj, BindingFlags invokeAttr, Binder? binder, object?[]? index, CultureInfo? culture) =>
            ContentToggles.IsOn(key);

        public override void SetValue(object? obj, object? value, BindingFlags invokeAttr, Binder? binder, object?[]? index, CultureInfo? culture) =>
            ContentToggles.Set(key, value is true);

        public override MethodInfo[] GetAccessors(bool nonPublic) => [];
        public override MethodInfo? GetGetMethod(bool nonPublic) => null;
        public override MethodInfo? GetSetMethod(bool nonPublic) => null;
        public override ParameterInfo[] GetIndexParameters() => [];
        public override object[] GetCustomAttributes(bool inherit) => [];
        public override object[] GetCustomAttributes(Type attributeType, bool inherit) => [];
        public override bool IsDefined(Type attributeType, bool inherit) => false;
    }
}
