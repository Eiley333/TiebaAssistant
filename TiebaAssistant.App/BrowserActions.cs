using System.Text.Json;
using TiebaAssistant.Infrastructure;

namespace TiebaAssistant.App;

public sealed partial class BrowserService
{
    private Task<bool> ActAsync(string display, string action, CancellationToken token) => Dispatch(async () =>
    {
        if (navigating || blocked != null || !TiebaService.IsTieba(new Uri(Web.Source))) return false;
        var script = """
          (() => {
            if(location.origin!=='https://tieba.baidu.com') return false;
            const shown=e=>e.getClientRects().length && getComputedStyle(e).visibility==='visible';
            const all=s=>[...document.querySelectorAll(s)].filter(shown);
            const text=e=>e?.innerText.trim();
            if(all('iframe[src*=captcha],iframe[src*=verify],[role=dialog],.dialog,.tang-popup,.error,.captcha,.verify-wrap').length) return false;
            const names=all('#userbar .user_name,#userbar .u_username,.u_menu .u_username,#userbar a[href^="/home/main"],.userbar .user-name,.user-info .user-name');
          """ + "if(!names.some(e=>text(e)===" + JsonSerializer.Serialize(display) + "))return false;" + action + "})()";
        token.ThrowIfCancellationRequested();
        var response = await Web.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(10), token);
        return response switch { "true" => true, "false" => false, _ => throw new InvalidOperationException("网页提交结果未知") };
    }, token);

    public Task<bool> ClickSignAsync(string display, string forum, CancellationToken token) => ActAsync(display,
        "const forum=" + JsonSerializer.Serialize(forum) + ";" + """
          if(location.pathname!=='/f'||new URL(location.href).searchParams.get('kw')!==forum) return false;
          const name=text(all('.card_title_fname,.forum-name,.forum_name,.forum-header h1')[0]);
          if(name!==forum && name!==forum+'吧') return false;
          const buttons=all('#sign_mod a,#sign_mod button,#sign_mod [role=button]').filter(e=>['签到','签到领经验'].includes(text(e)));
          if(buttons.length!==1 || buttons[0].disabled || buttons[0].getAttribute('aria-disabled')==='true') return false;
          buttons[0].click();
          return true;
        """, token);
}
