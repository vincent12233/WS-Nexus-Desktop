(async function sync() {
    let wait=3000, waiting=false;
    try {
        const sidebar=document.querySelector("#pane-side");
        if (sidebar) {
            const config=await chrome.runtime.sendMessage({op:"scope"});
            if (config?.state==="ready") {
                const {jid,reason}=await groupCatalog.inspect(sidebar,config.title);
                if (jid && sidebar.isConnected) {
                    const saved=await chrome.runtime.sendMessage({op:"observe",title:config.title,jid});
                    if (saved?.state==="saved") return;
                } else {
                    await chrome.runtime.sendMessage({op:"waiting",reason:reason??"row-changed"});
                    waiting=true;
                }
            }
        }
        wait=waiting ? 30000 : 12000;
    } catch {
        if (!chrome.runtime.id) return;
        wait=30000;
    }
    setTimeout(sync,wait);
})();
