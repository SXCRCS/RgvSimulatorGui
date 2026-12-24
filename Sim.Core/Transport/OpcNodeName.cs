using System.Text.RegularExpressions;

namespace Kean.Tools.RgvSimulatorGui.Transport
{
    /// <summary>
    /// OPC 节点名（ns 之后 s= 的那段）怎么拼：模板里 {server} 换成设备参数 server、{tag} 换成 readTag / writeTag。
    /// 老 RCS（经 SIMATIC NET）是 {server}.{tag}，如 S7 connection_19.DB2.100,b,10；
    /// 直连 PLC 自带 OPC 的 RCS 按 appsettings 的 Connections:OpcUaNode:{server}（缺省 ns=3;s="{tag}"），如 "PLC_WCS_22001"。
    /// </summary>
    public static class OpcNodeName
    {
        /// <summary>老 RCS 的拼法</summary>
        public const string Legacy = "{server}.{tag}";

        private static readonly Regex NodeIdPattern = new(@"^\s*ns\s*=\s*(\d+)\s*;\s*s\s*=(.*)$", RegexOptions.Singleline);

        /// <summary>按模板拼节点名；标签为空（没有这个方向，如没有下行的输送线）返回 null</summary>
        public static string Of(string template, string server, string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                return null;
            }
            return (string.IsNullOrEmpty(template) ? Legacy : template)
                .Replace("{server}", server ?? "")
                .Replace("{tag}", tag.Trim());
        }

        /// <summary>标签里要的字节数（DB553.0,b,84 → 84），解析不出来按 10</summary>
        public static int BytesOf(string tag)
        {
            string last = (tag ?? "").Split(',')[^1];
            return int.TryParse(last.Trim(), out int n) && n > 0 ? n : 10;
        }

        /// <summary>
        /// 拆 RCS 的节点地址模板 "ns=3;s=\"{tag}\"" → (3, "\"{tag}\"")；不是 ns=…;s=… 格式时整个当节点名模板，ns 为 null
        /// </summary>
        public static (int? Namespace, string Template) Split(string nodeIdTemplate)
        {
            var match = NodeIdPattern.Match(nodeIdTemplate ?? "");
            return match.Success ? (int.Parse(match.Groups[1].Value), match.Groups[2].Value) : (null, nodeIdTemplate);
        }
    }
}
