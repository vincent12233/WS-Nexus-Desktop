using System.Text.Json;

namespace Nexus;

public static partial class Assistant
{
    internal sealed partial class LocalModel
    {
        // Bind each background grant to a fixed transport before accepting a key.
        sealed record Endpoint(Provider? Provider,int Port)
        {
            public string Host=>Provider?.Host??$"127.0.0.1:{Port}";
            public string Prefix=>Provider?.Prefix??LocalPrefix;
            public string Name=>Provider?.Name??"local";

            public string Key(JsonElement args)
            {
                string secret=args.Text("secret",256),confirmed=args.Text("confirmHost",128);
                if(confirmed!="" && confirmed!=Host)
                    throw new ArgumentException("确认的服务地址与预览不符，请重新核对。");
                if(Provider!=null)Provider.CheckKey(secret,confirmed);
                else if(secret!="")throw new ArgumentException("本机模型不接受在线密钥。");
                return secret;
            }
        }

        static Endpoint Route(JsonElement args)
        {
            // Older automatic filing clients only knew TeamoRouter.
            var name=args.TryGetProperty("provider",out _)?args.Text("provider",24):"TeamoRouter";
            int port=args.Int("port");
            if(name=="local")
            {
                if(port is <1 or >65535)throw new ArgumentException("本机模型端口应为 1 至 65535 的整数。");
                return new(null,port);
            }
            if(port!=0)throw new ArgumentException("在线服务不能指定本机端口。");
            return new(Providers.SingleOrDefault(p=>p.Name==name)??throw new ArgumentException("请选择已支持的模型服务商。"),0);
        }
    }
}
