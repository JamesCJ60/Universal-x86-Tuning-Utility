using System;
using System.Configuration;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace Universal_x86_Tuning_Utility.Properties;

[SettingsProvider(typeof(InstallSettingsProvider))]
internal sealed partial class Settings
{
    internal void UpgradeIfRequired()
    {
        if (!SettingsUpgradeRequired) return;
        Upgrade();
        SettingsUpgradeRequired = false;
        Save();
    }
}

internal sealed class InstallSettingsProvider : LocalFileSettingsProvider, IApplicationSettingsProvider
{
    private static readonly Lazy<string?> UserFile = new(GetUserFile);

    private static string? GetUserFile()
    {
        var path = ConfigurationManager.OpenExeConfiguration(ConfigurationUserLevel.PerUserRoamingAndLocal).FilePath;
        var version = Directory.GetParent(path);
        var profile = version?.Parent;
        if (profile?.Parent == null) return null;
        var split = profile.Name.LastIndexOf("_Path_", StringComparison.Ordinal);
        if (split < 0) return null;

        var dll = Path.Combine(AppContext.BaseDirectory, typeof(Settings).Assembly.GetName().Name + ".dll");
        var name = profile.Name[..split] + "_Url_" + UrlHash(new Uri(dll).ToString());
        return Path.Combine(profile.Parent.FullName, name, version!.Name, "user.config");
    }

    private static string UrlHash(string url)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(url.ToUpperInvariant());
        var bytes = SHA1.HashData(stream.ToArray());
        const string alphabet = "abcdefghijklmnopqrstuvwxyz012345";
        var hash = new StringBuilder(32);
        for (int i = 0; i < bytes.Length; i += 5)
        {
            for (int j = 0; j < 5; j++) hash.Append(alphabet[bytes[i + j] & 31]);
            hash.Append(alphabet[(bytes[i] >> 5) | ((bytes[i + 3] & 96) >> 2)]);
            hash.Append(alphabet[(bytes[i + 1] >> 5) | ((bytes[i + 4] & 96) >> 2)]);
            hash.Append(alphabet[(bytes[i + 2] >> 5) | ((bytes[i + 3] & 128) >> 4) | ((bytes[i + 4] & 128) >> 3)]);
        }
        return hash.ToString();
    }

    private static ClientSettingsSection Open(string file)
    {
        var target = new FileInfo(file);
        var profile = target.Directory!.Parent!;
        if (target.LinkTarget != null || target.Directory.LinkTarget != null || profile.LinkTarget != null || profile.Parent!.LinkTarget != null)
            throw new ConfigurationErrorsException("The settings path contains a link.");

        var map = new ExeConfigurationFileMap
        {
            ExeConfigFilename = Path.Combine(AppContext.BaseDirectory, typeof(Settings).Assembly.GetName().Name + ".dll.config"),
            RoamingUserConfigFilename = file
        };
        var config = ConfigurationManager.OpenMappedExeConfiguration(map, ConfigurationUserLevel.PerUserRoaming);
        return config.GetSection("userSettings/" + typeof(Settings).FullName) as ClientSettingsSection
            ?? throw new ConfigurationErrorsException("The application settings section is missing.", map.ExeConfigFilename, 0);
    }

    public override SettingsPropertyValueCollection GetPropertyValues(SettingsContext context, SettingsPropertyCollection properties)
    {
        if (UserFile.Value is not string file) return base.GetPropertyValues(context, properties);
        var previous = File.Exists(file) ? null : PreviousFile(file);
        var settings = Open(previous ?? file).Settings;
        var values = new SettingsPropertyValueCollection();
        foreach (SettingsProperty property in properties)
        {
            var value = new SettingsPropertyValue(property);
            if ((previous == null || property.Name != nameof(Settings.SettingsUpgradeRequired)) &&
                settings.Get(property.Name)?.Value.ValueXml is XmlNode node)
                value.SerializedValue = node.InnerText;
            value.IsDirty = false;
            values.Add(value);
        }
        return values;
    }

    public override void SetPropertyValues(SettingsContext context, SettingsPropertyValueCollection values)
    {
        if (UserFile.Value is not string file)
        {
            base.SetPropertyValues(context, values);
            return;
        }

        ClientSettingsSection? section = null;
        foreach (SettingsPropertyValue value in values)
        {
            if (!value.IsDirty) continue;
            section ??= Open(file);
            var setting = section.Settings.Get(value.Name);
            if (setting == null)
            {
                setting = new SettingElement(value.Name, SettingsSerializeAs.String);
                section.Settings.Add(setting);
            }
            var node = new XmlDocument().CreateElement("value");
            node.InnerText = value.SerializedValue as string ?? "";
            setting.Value.ValueXml = node;
        }
        if (section == null) return;
        section.CurrentConfiguration.Save(ConfigurationSaveMode.Modified);
        foreach (SettingsPropertyValue value in values) value.IsDirty = false;
    }

    private static string? PreviousFile(string file)
    {
        var folder = Directory.GetParent(file)!;
        var profile = folder.Parent!;
        if (!profile.Exists || profile.LinkTarget != null) return null;
        var current = Version.Parse(folder.Name);
        return profile.EnumerateDirectories()
            .Where(dir => dir.LinkTarget == null && Version.TryParse(dir.Name, out var version) && version < current)
            .OrderByDescending(dir => Version.Parse(dir.Name))
            .Select(dir => Path.Combine(dir.FullName, "user.config"))
            .FirstOrDefault(File.Exists);
    }

    void IApplicationSettingsProvider.Upgrade(SettingsContext context, SettingsPropertyCollection properties)
    {
        if (UserFile.Value is not string file)
        {
            base.Upgrade(context, properties);
            return;
        }

        var previous = PreviousFile(file);
        if (previous == null) return;

        var settings = Open(previous).Settings;
        var values = new SettingsPropertyValueCollection();
        foreach (SettingsProperty property in properties)
        {
            var entry = settings.Get(property.Name);
            if (entry?.ElementInformation.Source == previous && entry.Value.ValueXml is XmlNode node)
                values.Add(new SettingsPropertyValue(property) { SerializedValue = node.InnerText, IsDirty = true });
        }
        SetPropertyValues(context, values);
    }
}
