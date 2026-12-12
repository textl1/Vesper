using System.Collections.Generic;

namespace Jarvis.Core.Commands
{
    /// <summary>
    /// Одна пользовательская команда из jarvis_commands.json.
    /// </summary>
    public class CommandDefinition
    {
        public string Name { get; set; } = "";
        public string Pack { get; set; } = "";
        public List<string> Phrases { get; set; } = new List<string>();
        public string Phrase { get; set; } = "";
        public string Reply { get; set; } = "";
        public bool Confirm { get; set; }
        public bool User { get; set; }
        public bool Enabled { get; set; } = true;
        public string App { get; set; } = "";
        public List<Dictionary<string, object>> Steps { get; set; } = new List<Dictionary<string, object>>();
    }

    public class CommandsFile
    {
        public string _help { get; set; } = "";
        public List<CommandDefinition> Commands { get; set; } = new List<CommandDefinition>();
    }
}
