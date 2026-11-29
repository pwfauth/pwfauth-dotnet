using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;
namespace PWFAuth.Tests {
public class ServerAuthTests {
    static readonly MethodInfo VerifyMethod=typeof(PwfClient).Assembly.GetType("PWFAuth.ServerAuth")!.GetMethod("Verify",BindingFlags.NonPublic|BindingFlags.Static)!;
    static void Refused(object[] args) => Assert.IsType<PwfSecurityException>(Assert.Throws<TargetInvocationException>(()=>VerifyMethod.Invoke(null,args)).InnerException);
    [Fact] public void RealSignatureRejectsTampering() {
        // PWF-REPLY-V1 (the arguments after the signature: query, authorization, app secret, version)
        var v=JsonDocument.Parse(File.ReadAllText("signed-reply.json")).RootElement;
        object[] args={v.GetProperty("nonce").GetString()!,v.GetProperty("method").GetString()!,v.GetProperty("path").GetString()!,Encoding.UTF8.GetBytes(v.GetProperty("request").GetString()!),v.GetProperty("status").GetInt32(),Encoding.UTF8.GetBytes(v.GetProperty("body").GetString()!),v.GetProperty("signature").GetString()!,"","","",1};
        VerifyMethod.Invoke(null,args);
        object[] changed={new string('b',64),"GET","/api/auth/heartbeat.php",Encoding.UTF8.GetBytes("{}"),401,Encoding.UTF8.GetBytes("{}"),"AAAA"};
        for(int i=0;i<changed.Length;i++) {var bad=(object[])args.Clone();bad[i]=changed[i];Refused(bad);}
        foreach(var signature in new[]{"","!"}) {var bad=(object[])args.Clone();bad[6]=signature;Refused(bad);}
        {var asV2=(object[])args.Clone();asV2[10]=2;Refused(asV2);}   // a V1 signature never passes as V2
    }
    [Fact] public void RealSignatureV2BindsQueryAuthorizationAndAppSecret() {
        var v=JsonDocument.Parse(File.ReadAllText("signed-reply-v2.json")).RootElement;
        string full=v.GetProperty("path").GetString()!;
        int q=full.IndexOf('?');
        object[] args={v.GetProperty("nonce").GetString()!,v.GetProperty("method").GetString()!,full.Substring(0,q),Encoding.UTF8.GetBytes(v.GetProperty("request").GetString()!),v.GetProperty("status").GetInt32(),Encoding.UTF8.GetBytes(v.GetProperty("body").GetString()!),v.GetProperty("signature").GetString()!,full.Substring(q+1),v.GetProperty("authorization").GetString()!,v.GetProperty("app_secret").GetString()!,2};
        VerifyMethod.Invoke(null,args);
        foreach(var (i,value) in new (int,object)[]{(0,new string('b',64)),(1,"POST"),(2,"/api/app/info.php"),(3,Encoding.UTF8.GetBytes("{}")),(4,401),(5,Encoding.UTF8.GetBytes("{}")),(6,"AAAA"),
            (7,""),(7,"lang=de"),(8,""),(8,"Bearer TEST-KEY-0002"),(9,""),(9,new string('b',64))}) {var bad=(object[])args.Clone();bad[i]=value;Refused(bad);}
        {var asV1=(object[])args.Clone();asV1[10]=1;Refused(asV1);}   // nor a V2 signature as V1
    }
    [Theory]
    [InlineData("http://pwfauth.com")][InlineData("https://evil.test")][InlineData("https://pwfauth.com.evil.test")][InlineData("https://pwfauth.com@evil.test")][InlineData("https://pwfauth.com:444")][InlineData("https://pwfauth.com/api")]
    [InlineData("http://localhost.evil.test")][InlineData("http://127.0.0.1.evil.test")][InlineData("http://evil.test/127.0.0.1")][InlineData("http://user@127.0.0.1")][InlineData("http://127.0.0.1@evil.test")]
    [InlineData("http://192.168.1.10")][InlineData("http://10.0.0.1")][InlineData("http://0.0.0.0")][InlineData("ftp://127.0.0.1")][InlineData("file://localhost/c:/x")]
    [InlineData("http://127.0.0.1/a?b=c")][InlineData("http://127.0.0.1/a#b")][InlineData("http://127.0.0.1/a%2F..")][InlineData("http://127.0.0.1//evil")][InlineData("http://127.0.0.1\\evil")]
    // 1.5.1: a server on this computer is refused too (1.5.0 accepted these)
    [InlineData("http://127.0.0.1")][InlineData("http://127.0.0.1:8093")][InlineData("http://localhost/pwfauth")]
    [InlineData("http://LOCALHOST:8080/pwf-auth/v2/")][InlineData("https://localhost:8443")][InlineData("http://[::1]:8080")]
    public void RejectsOtherOrigins(string url) {Assert.Throws<PwfSecurityException>(()=>new PwfClient(new PwfClientOptions{AppSecret=new string('a',64),BaseUrl=url}));}
    [Theory]
    [InlineData("https://pwfauth.com")][InlineData("https://pwfauth.com/")]
    public void AcceptsProductionOnly(string url) {using(var c=new PwfClient(new PwfClientOptions{AppSecret=new string('a',64),BaseUrl=url})){Assert.NotNull(c);}}
    [Fact] public async Task UnsignedReplyRejected() {
        using(var http=new System.Net.Http.HttpClient(new FakeHandler(r=>new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new System.Net.Http.StringContent(new CryptoEnvelope(new string('a',64)).Encrypt("{\"success\":true,\"session_id\":\"fake\"}"))})))
        using(var client=new PwfClient(new PwfClientOptions{AppSecret=new string('a',64)},http)) {await Assert.ThrowsAsync<PwfSecurityException>(()=>client.LoginAsync("anything"));Assert.False(client.IsSignedIn);}
    }
}}
