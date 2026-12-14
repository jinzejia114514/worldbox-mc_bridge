using System;
using System.Collections.Generic;

namespace WbMcBridge.Be
{
    /// <summary>
    /// 一个协议号对应的一档"能力点"。
    ///
    /// Bedrock 的 packet id **只追加、不重排**（删除只留空号），所以按能力点分档比按版本号分档省钱：
    /// 60 个协议号只落在少数几档上，每档一个 <see cref="BeCodec"/>，档内所有版本共用同一套布局。
    /// 这和 CloudburstMC/Protocol 的 per-version codec 增量是同一个思路，只是我们只实现用得到的十几个包。
    ///
    /// **每个字段都必须能指到来源。**查不到来源的差异不要往这里猜，宁可加 TODO 留着。
    /// </summary>
    public sealed class BeCodec
    {
        /// <summary>这一档的最低协议号，同时也是档位 id</summary>
        public readonly int Key;

        /// <summary>档位代表版本名，只用于日志</summary>
        public readonly string Name;

        /// <summary>
        /// 这个协议有没有 RequestNetworkSettings / NetworkSettings 这一对包。
        /// 有它之后服务端才能在下发 Login 之前把压缩算法和阈值谈掉；没有的版本从头到尾不压缩。
        /// </summary>
        public readonly bool NetworkSettings;

        public BeCodec(int key, string name, bool networkSettings)
        {
            Key = key;
            Name = name;
            NetworkSettings = networkSettings;
        }
    }

    /// <summary>
    /// Bedrock 协议号 ↔ 版本名，以及"这个协议号用哪一档 codec"。
    ///
    /// 版本号来自 <see href="https://minecraft.wiki/w/Bedrock_Protocol_version_numbers"/>，
    /// 只收正式版；beta 的协议号不单列，落到同一档里没有意义。
    /// 起点是 354（1.11.0，村庄更新）。
    /// </summary>
    public static class BeVersions
    {
        /// <summary>最低支持协议号：1.11.0（村庄更新）</summary>
        public const int MinProtocol = 354;

        /// <summary>
        /// 表里最高的正式版协议号（26.70）。
        /// 这不等于"支持到 26.70"：RakNet 只覆盖到 26.50 之前的客户端，见 <see cref="TransportNote"/>。
        /// </summary>
        public const int MaxKnownProtocol = 2259;

        /// <summary>RakNet 能覆盖到的最后一个可用协议号档位（1.26.51 前后，之后默认走 NetherNet）</summary>
        public const string TransportNote =
            "RakNet 覆盖 1.11 → 1.26.5x；26.50 起 NetherNet(WebRTC) 成为默认传输，26.60 起 RakNet 弃用。";

        /// <summary>协议号 → 版本名。只收正式版，同一协议号的多个小版本取最新的写。</summary>
        private static readonly Dictionary<int, string> _names = new Dictionary<int, string>
        {
            { 354, "1.11.0" },
            { 361, "1.12.0" },
            { 388, "1.13.0" },
            { 389, "1.14.0" },
            { 390, "1.14.60" },
            { 407, "1.16.0" },
            { 408, "1.16.20" },
            { 419, "1.16.100" },
            { 422, "1.16.200" },
            { 431, "1.16.220" },
            { 440, "1.17.0" },
            { 448, "1.17.10" },
            { 465, "1.17.30" },
            { 471, "1.17.40" },
            { 475, "1.18.0" },
            { 486, "1.18.10" },
            { 503, "1.18.30" },
            { 527, "1.19.0" },
            { 534, "1.19.10" },
            { 544, "1.19.20" },
            { 545, "1.19.21" },
            { 554, "1.19.30" },
            { 557, "1.19.40" },
            { 560, "1.19.50" },
            { 567, "1.19.60" },
            { 568, "1.19.62" },
            { 575, "1.19.70" },
            { 582, "1.19.83" },
            { 589, "1.20.0" },
            { 594, "1.20.10" },
            { 618, "1.20.30" },
            { 622, "1.20.40" },
            { 630, "1.20.50" },
            { 649, "1.20.60" },
            { 662, "1.20.70" },
            { 671, "1.20.80" },
            { 685, "1.21.0" },
            { 686, "1.21.2" },
            { 712, "1.21.20" },
            { 729, "1.21.30" },
            { 748, "1.21.40" },
            { 766, "1.21.50" },
            { 776, "1.21.60" },
            { 786, "1.21.70" },
            { 800, "1.21.80" },
            { 818, "1.21.92" },
            { 819, "1.21.94" },
            { 827, "1.21.100" },
            { 844, "1.21.111" },
            { 859, "1.21.123" },
            { 860, "1.21.124" },
            { 898, "1.21.132" },
            { 924, "26.3" },
            { 944, "26.13" },
            { 975, "26.23" },
            { 1001, "26.35" },
            { 2168, "26.44" },
            { 2169, "26.45" },
            { 2193, "26.52" },
            { 2225, "26.66" },
            { 2259, "26.70" },
        };

        /// <summary>
        /// 能力点档位，按 Key 升序。新增档位时插在这里，<see cref="CodecFor"/> 靠它二分。
        ///
        /// 目前只落了网络设置/压缩这一档，因为它是唯一一条已经确认过的分界：
        /// 1.19.30（554）之前没有 RequestNetworkSettings，Login 是第一个包。
        /// 其余几何差异（StartGame、LevelChunk 的子区块格式）留到各自的实现阶段再加档，
        /// 不要在这里先猜。
        /// </summary>
        private static readonly BeCodec[] _codecs =
        {
            new BeCodec(354, "1.11.0", false),
            new BeCodec(554, "1.19.30", true),
        };

        /// <summary>协议号 → 版本名；不认识就返回 "unknown(&lt;协议号&gt;)"</summary>
        public static string NameOf(int protocol)
        {
            string name;
            if (_names.TryGetValue(protocol, out name))
            {
                return name;
            }
            return "unknown(" + protocol + ")";
        }

        /// <summary>是不是收录在表里的正式版协议号</summary>
        public static bool Known(int protocol)
        {
            return _names.ContainsKey(protocol);
        }

        /// <summary>协议号能不能处理（落在最低档之上）</summary>
        public static bool Supported(int protocol)
        {
            return protocol >= MinProtocol;
        }

        /// <summary>取该协议号对应的 codec 档位；低于最低档返回 null</summary>
        public static BeCodec CodecFor(int protocol)
        {
            if (protocol < MinProtocol)
            {
                return null;
            }
            BeCodec best = _codecs[0];
            for (int i = 1; i < _codecs.Length; i++)
            {
                if (_codecs[i].Key > protocol)
                {
                    break;
                }
                best = _codecs[i];
            }
            return best;
        }

        /// <summary>所有已知协议号，升序（日志和离线检查用）</summary>
        public static int[] AllProtocols()
        {
            var list = new List<int>(_names.Keys);
            list.Sort();
            return list.ToArray();
        }
    }
}
