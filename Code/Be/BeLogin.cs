using System;
using WbMcBridge.Be.RakNet;

namespace WbMcBridge.Be
{
    /// <summary>基岩版 Login(0x01) 的解析：协议号、令牌缓冲、显示名与 XUID。</summary>
    internal static class BeLogin
    {
        /// <summary>
        /// 解析登录包：协议号（大端 i32）→ 令牌缓冲区（varint 长度）→ 链 / 客户端令牌（各自 li32 长度 + UTF-8）。
        /// 只取显示名和 XUID 用于日志与化身名，不做签名校验。
        /// </summary>
        internal static void Read(RakNetSession s, BeReader body)
        {
            try
            {
                if (body.Remaining < 4)
                {
                    BeLog.Info("[be] Login from " + s.Remote + " (truncated)");
                    return;
                }
                int protocolVersion = (body.U8() << 24) | (body.U8() << 16) | (body.U8() << 8) | body.U8();
                uint tokenLen = body.VarUInt();
                if (!body.Ok || tokenLen == 0 || tokenLen > (uint)body.Remaining || tokenLen > 1 << 20)
                {
                    BeLog.Info("[be] Login from " + s.Remote + " (bad token length)");
                    return;
                }
                var tokens = new BeReader(body.Raw((int)tokenLen));
                string authJwt = ReadLittleString(tokens);
                string clientJwt = ReadLittleString(tokens);

                string name = null;
                string xuid = null;
                ExtractIdentity(authJwt, clientJwt, out name, out xuid);
                name = SanitizeName(name);
                s.PlayerName = name;
                s.PlayerXuid = xuid ?? "";
                BeLog.Info("[be] Login protocol=" + protocolVersion + " name=" + s.PlayerName
                    + " xuid=" + (s.PlayerXuid.Length > 0 ? s.PlayerXuid : "?") + " from " + s.Remote);
            }
            catch (Exception e)
            {
                BeLog.Info("[be] Login parse failed: " + e.Message);
            }
        }

        /// <summary>显示名会直接写进 WorldBox 单位名：只留 24 个可打印字符，空名回退。</summary>
        private static string SanitizeName(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return "Bedrock";
            }
            var sb = new System.Text.StringBuilder(24);
            for (int i = 0; i < raw.Length && sb.Length < 24; i++)
            {
                char c = raw[i];
                if (c >= 0x20 && c != 0x7F)
                {
                    sb.Append(c);
                }
            }
            return sb.Length == 0 ? "Bedrock" : sb.ToString();
        }

        private static string ReadLittleString(BeReader r)
        {
            if (r.Remaining < 4)
            {
                return null;
            }
            uint len = r.U32();
            if (len == 0 || len > (uint)r.Remaining || len > 1 << 20)
            {
                return null;
            }
            return System.Text.Encoding.UTF8.GetString(r.Raw((int)len));
        }

        private static void ExtractIdentity(string authJwt, string clientJwt, out string name, out string xuid)
        {
            name = null;
            xuid = null;
            try
            {
                // 旧格式是 {"chain":[...]}；新格式把链包在 Certificate 字符串里
                var auth = Newtonsoft.Json.Linq.JObject.Parse(authJwt);
                var chain = auth["chain"] as Newtonsoft.Json.Linq.JArray;
                if (chain == null && auth["Certificate"] is Newtonsoft.Json.Linq.JValue cert && cert.Type == Newtonsoft.Json.Linq.JTokenType.String)
                {
                    auth = Newtonsoft.Json.Linq.JObject.Parse((string)cert);
                    chain = auth["chain"] as Newtonsoft.Json.Linq.JArray;
                }

                // 客户端令牌的 extraData 里有 displayName / XUID；链令牌里也有一份
                var clientPayload = Newtonsoft.Json.Linq.JObject.Parse(JwtPayload(clientJwt));
                ReadExtraData(clientPayload, ref name, ref xuid);
                if (chain != null)
                {
                    for (int i = 0; i < chain.Count && (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(xuid)); i++)
                    {
                        try
                        {
                            var payload = Newtonsoft.Json.Linq.JObject.Parse(JwtPayload((string)chain[i]));
                            ReadExtraData(payload, ref name, ref xuid);
                        }
                        catch (Exception e)
                        {
                            BeLog.Info("[be] login chain token skipped: " + e.Message);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                // 令牌不是标准 JWT 就保持默认名
                BeLog.Info("[be] login token parse failed: " + e.Message);
            }
        }

        private static void ReadExtraData(Newtonsoft.Json.Linq.JObject payload, ref string name, ref string xuid)
        {
            var extra = payload["extraData"] as Newtonsoft.Json.Linq.JObject
                ?? payload["ExtraData"] as Newtonsoft.Json.Linq.JObject;
            if (extra == null)
            {
                return;
            }
            if (string.IsNullOrEmpty(name))
            {
                name = (string)extra["displayName"] ?? (string)extra["DisplayName"];
            }
            if (string.IsNullOrEmpty(xuid))
            {
                xuid = (string)extra["XUID"] ?? (string)extra["xuid"] ?? (string)extra["Xuid"];
            }
        }

        private static string JwtPayload(string jwt)
        {
            if (string.IsNullOrEmpty(jwt))
            {
                return "{}";
            }
            string[] parts = jwt.Split('.');
            if (parts.Length < 2)
            {
                return "{}";
            }
            string p = parts[1].Replace('-', '+').Replace('_', '/');
            switch (p.Length % 4)
            {
                case 2: p += "=="; break;
                case 3: p += "="; break;
                case 1: return "{}";
            }
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(p));
        }
    }
}
