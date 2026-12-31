using System.Text.Json;
using TiebaAssistant.Infrastructure;

namespace TiebaAssistant.App;

public sealed partial class BrowserService
{
    private Task<bool> ActAsync(string display, string action, CancellationToken token, string? profile = null) => Dispatch(async () =>
    {
        if (dialogError != null) throw dialogError;
        if (navigating || blocked != null || !TiebaService.IsTieba(new Uri(Web.Source))) return false;
        var identityCheck = profile == null
            ? "if(!names.some(e=>text(e)===" + JsonSerializer.Serialize(display) + "))return false;"
            : "const expectedProfile=" + JsonSerializer.Serialize(profile) + ";" + """
              const me=all('.left-nav-wrapper .main a.menu-item').filter(a=>text(a)==='我的' &&
                a.origin===location.origin && a.pathname==='/home/main');
              if(me.length!==1 || !all('.top-nav-bar .user-or-login img.user-avatar').length ||
                 new URL(me[0].href).searchParams.get('id')!==expectedProfile) return false;
              """;
        var script = """
          (() => {
            if(location.origin!=='https://tieba.baidu.com') return false;
            const shown=e=>e.getClientRects().length && getComputedStyle(e).visibility==='visible';
            const all=s=>[...document.querySelectorAll(s)].filter(shown);
            const text=e=>e?.innerText.trim();
            if(all('iframe[src*=captcha],iframe[src*=verify],[role=dialog],.dialog,.tang-popup,.error,.captcha,.verify-wrap').length) return false;
            const names=all('#userbar .user_name,#userbar .u_username,.u_menu .u_username,#userbar a[href^="/home/main"],.userbar .user-name,.user-info .user-name');
          """ + identityCheck + action + "})()";
        token.ThrowIfCancellationRequested();
        var response = await Web.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(10), token);
        return response switch { "true" => true, "false" => false, _ => throw new InvalidOperationException("网页提交结果未知") };
    }, token);

    public Task<bool> ClickSignAsync(string display, string forum, string? profile, CancellationToken token) => ActAsync(display,
        "const forum=" + JsonSerializer.Serialize(forum) + ";" + """
          if(location.pathname!=='/f'||new URL(location.href).searchParams.get('kw')!==forum) return false;
          const headings=all('.head-container .forum-desc .forum-name');
          if(headings.length){
            if(headings.length!==1 || ![forum,forum+'吧'].includes(text(headings[0])))return false;
            const header=headings[0].closest('.head-container');
            if(all('.forum-operate button,.forum-operate [role=button],.forum-operate .operate-btn')
               .some(e=>header.contains(e) && /^\+?关注$/.test(text(e).replace(/\s/g,''))))return false;
            const signs=all('.forum-operate .follow-sign').filter(b=>header.contains(b));
            if(signs.length!==1 || text(signs[0])!=='签到' ||
               signs[0].closest('[disabled],[aria-disabled=true],.disabled'))return false;
            signs[0].click();
            return true;
          }
          const name=text(all('.card_title_fname,.forum_name,.forum-header h1')[0] || all('.forum-name')[0]);
          if(name!==forum && name!==forum+'吧') return false;
          const buttons=all('#sign_mod a,#sign_mod button,#sign_mod [role=button]').filter(e=>['签到','签到领经验'].includes(text(e)));
          if(buttons.length!==1 || buttons[0].disabled || buttons[0].getAttribute('aria-disabled')==='true') return false;
          buttons[0].click();
          return true;
        """, token, profile);
}
