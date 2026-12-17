chrome.runtime.onMessage.addListener((message, sender, reply) => {
    if (sender.id !== chrome.runtime.id || sender.frameId !== 0 ||
        sender.origin !== "https://web.whatsapp.com" || sender.tab?.incognito) return false;
    const host = "com.wsnexus.groupcatalog";
    const keys = Object.keys(message ?? {}).sort().join(",");
    const valid = keys === "op" && ["scope","waiting"].includes(message.op) ||
        keys === "op,reason" && message.op === "waiting" && ["no-store","no-index","no-key","invalid-key","ambiguous","lookup-error","no-row","row-changed"].includes(message.reason) ||
        keys === "jid,op,title" && message.op === "observe" && typeof message.title === "string" &&
        message.title.length <= 180 && typeof message.jid === "string" && /^[0-9]{5,20}(?:-[0-9]{5,20})?@g\.us$/.test(message.jid);
    if (!valid) return false;
    const tabId=sender.tab?.id;
    function status(badge,title) {
        if (tabId===undefined) return;
        Promise.all([
            chrome.action.setBadgeText({tabId,text:badge}),
            chrome.action.setTitle({tabId,title:"WS Nexus · "+title})
        ]).catch(()=>{}); // The tab can close while the native host is replying.
    }
    chrome.runtime.sendNativeMessage(host, message).then(response=>{
        if (response.state==="ready") status("查","已连接本机，正在定位指定测试群");
        else if (response.state==="waiting") status("等","已连接本机，等待该群可核对的 JID");
        else if (response.state==="saved") status("✓","群名与 JID 已送达本机");
        else if (response.state==="offline") status("离线","请打开 WS Nexus 测试群隔离窗口");
        else status("!","请求未被当前工作区接受");
        reply(response);
    },()=>{
        status("!","Chrome 未能连接本机主机，请核对扩展身份及本机注册");
        reply({state:"offline"});
    });
    return true;
});
