using System;
using System.IO;
class Stub {
    static int Main(string[] args) {
        Console.OutputEncoding=new System.Text.UTF8Encoding(false);
        string mode=Environment.GetEnvironmentVariable("MANUAL_FIXTURE");
        if(mode=="error")return 1;
        if(mode=="latest" || mode=="withdrawn"){Console.WriteLine(mode=="latest"?"up-to-date":"no-release");return 0;}
        string hash=new string('a',64);
        if(args[0]=="stage"){
            if(args.Length!=2 || args[1]!=hash)return 1;
            File.WriteAllText("staged",hash);
        }else if(args[0]!="check")return 2;
        Console.WriteLine("{\"version\":\"1.0.9\",\"notes\":\""+(mode=="empty"?"":"修复手动更新")+"\",\"offer_sha256\":\""+hash+"\"}");
        return 0;
    }
}
