using System.Reflection;
using System.Windows.Markup;
using System.Xml;

namespace Morror
{
    internal static class LocalizedXaml
    {
        internal static T Load<T>(string resource)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
            {
                if (Localization.Language != Localization.English)
                    return (T)XamlReader.Load(stream);

                var markup = new XmlDocument { XmlResolver = null, PreserveWhitespace = true };
                markup.Load(stream);
                markup.DocumentElement.SetAttribute("Language", "en-US");
                foreach (XmlElement element in markup.GetElementsByTagName("*"))
                    foreach (XmlAttribute attribute in element.Attributes)
                    {
                        switch (attribute.LocalName)
                        {
                            case "Title":
                            case "Text":
                            case "Content":
                            case "Header":
                            case "ToolTip":
                            case "AutomationProperties.Name":
                            case "AutomationProperties.HelpText":
                            case "Value":
                                attribute.Value = Localization.Text(attribute.Value);
                                break;
                        }
                    }
                using (var reader = new XmlNodeReader(markup))
                    return (T)XamlReader.Load(reader);
            }
        }
    }
}
