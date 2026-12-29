using System;
using System.IO;
using System.Diagnostics;
using System.Threading;
class Stub {
    static int Main(string[] args) {
        Console.OutputEncoding=new System.Text.UTF8Encoding(false);
        string mode=Environment.GetEnvironmentVariable("MANUAL_FIXTURE");
        if(mode=="hang") {
            if(args.Length!=1 || args[0]!="check") return 2;
            File.AppendAllText("helper-starts", Process.GetCurrentProcess().Id + Environment.NewLine);
            var limit=Stopwatch.StartNew();
            while(!File.Exists("helper-release") && limit.Elapsed.TotalSeconds<40) Thread.Sleep(20);
            mode="same";
        }
        if(mode=="error")return 1;
        if(mode=="same" || mode=="same-empty" || mode=="wrong-current") {
            if(args.Length!=1 || args[0]!="check") return 2;
            Console.WriteLine("{\"result\":\"current-release\",\"version\":\"" + (mode=="wrong-current"?"1.0.7":"1.0.8") +
                "\",\"notes\":\"" + (mode=="same-empty"?"CheZhi Campus Public 1.0.8":"修复托盘恢复；新增手动更新选择") + "\"}");
            return 0;
        }
        if(mode=="not-applicable"){Console.WriteLine("no-applicable-update");return 0;}
        if(mode=="latest" || mode=="withdrawn"){Console.WriteLine(mode=="latest"?"up-to-date":"no-release");return 0;}
        string hash=new string('a',64);
        if(args[0]=="stage-desktop"){
            if(args.Length!=2 || args[1]!=hash)return 1;
            if(mode=="invalid") { Console.WriteLine("stage-integrity"); return 1; }
            Console.Error.WriteLine("{\"phase\":\"downloading\",\"downloaded\":12582912,\"total\":25165824}");
            if (mode=="interrupted") {
                Thread.Sleep(250);
                Console.Error.WriteLine("{\"phase\":\"reconnecting\",\"downloaded\":12582912,\"total\":25165824,\"retry_seconds\":1}");
                if (Console.OpenStandardInput().ReadByte()==1) File.WriteAllText("stage-cancelled", "yes");
                return 1;
            }
            File.WriteAllText("staged",hash);
        }else if(args[0]!="check")return 2;
        Console.WriteLine("{\"version\":\"1.0.9\",\"bytes\":25165824,\"notes\":\""+(mode=="empty"?"":"修复手动更新 https://example.invalid/releases")+"\",\"offer_sha256\":\""+hash+"\"}");
        return 0;
    }
}
