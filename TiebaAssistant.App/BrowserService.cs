using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using TiebaAssistant.Core;
using TiebaAssistant.Infrastructure;

namespace TiebaAssistant.App;

public sealed partial class BrowserService(JsonStore store) : IBrowser
{
    private WebView2? view;
    private CoreWebView2 Web => view?.CoreWebView2 ??
        throw new SiteException(Problem.Browser, "网页组件不可用，请检查 WebView2 运行时并重启软件。");
    private Dispatcher UI => view?.Dispatcher ?? throw new SiteException(Problem.Browser, "浏览器尚未就绪。");
    public event Action? Changed;
    private bool navigating;
    private TaskCompletionSource? navigation;
    private SiteException? dialogError;
    public Func<bool>? ConfirmLeave { get; set; }
    private ulong lastNavigation;
    private string? blocked;
    // 在桌面版宽度下显示“我的”和关注列表。WebView2 从后台切回时可能恢复站点缩放。
    private const double DesktopWidth = 1360;

    public async Task AttachAsync(WebView2 host, CancellationToken token)
    {
        view = host;
        var version = await Task.Run(() => CoreWebView2Environment.GetAvailableBrowserVersionString(), token);
        if (string.IsNullOrWhiteSpace(version)) throw new WebView2RuntimeNotFoundException();
        var env = await CoreWebView2Environment.CreateAsync(null, store.Profile,
            new CoreWebView2EnvironmentOptions { Language = "zh-CN" }).WaitAsync(TimeSpan.FromSeconds(35), token);
        void FitPage()
        {
            if (host.ActualWidth > 0)
                host.ZoomFactor = Math.Clamp(host.ActualWidth / DesktopWidth, 0.4, 1.0);
        }
        FitPage();
        await host.EnsureCoreWebView2Async(env).WaitAsync(TimeSpan.FromSeconds(35), token);
        host.SizeChanged += (_, _) => FitPage();
        host.IsVisibleChanged += (_, _) => { if (host.IsVisible) FitPage(); };
        FitPage();
        // 浏览器在帖子助手页不可见。原生离开确认会锁住宿主窗口，不能等它自行消失。
        Web.Settings.AreDefaultScriptDialogsEnabled = false;
        Web.ScriptDialogOpening += HandleDialog;
        Web.Settings.IsPasswordAutosaveEnabled = false;
        Web.Settings.IsGeneralAutofillEnabled = false;
        Web.Settings.IsWebMessageEnabled = false;
        Web.Settings.AreHostObjectsAllowed = false;
        Web.Settings.AreDevToolsEnabled = false;
        Web.Settings.AreDefaultContextMenusEnabled = false;
        Web.NavigationStarting += (_, e) =>
        {
            lastNavigation = e.NavigationId;
            dialogError = null;
            navigating = true;
            blocked = null;
            if (e.Uri != "about:blank" && !Allowed(e.Uri))
            {
                blocked = "已阻止非百度网页，请在官方网页中操作。";
                e.Cancel = true;
            }
        };
        Web.NavigationCompleted += (_, e) =>
        {
            if (lastNavigation != e.NavigationId) return;
            navigating = false;
            if (e.HttpStatusCode is 403 or 429) blocked = "访问受限，请在账号管理中人工处理。";
            else if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                blocked ??= "网页连接失败，请检查网络。";
            Changed?.Invoke();
        };
        Web.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (e.IsUserInitiated && Allowed(e.Uri)) Web.Navigate(e.Uri);
        };
        Web.DownloadStarting += (_, e) => e.Cancel = true;
        Web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        Web.ProcessFailed += (_, _) => { blocked = "浏览器进程异常，请重新启动软件。"; Changed?.Invoke(); };
    }

    private async void HandleDialog(object? sender, CoreWebView2ScriptDialogOpeningEventArgs args)
    {
        var pending = navigation;
        var leave = args.Kind == CoreWebView2ScriptDialogKind.Beforeunload;
        var host = view!;
        var owner = System.Windows.Window.GetWindow(host);
        var foreground = owner is { IsVisible: true, IsEnabled: true, IsActive: true };
        var interactive = foreground && host.IsVisible && host.IsEnabled;
        // 不在 WebView2 回调栈中打开 WPF 模态对话框。取消时立即唤醒导航等待者，
        // 即使浏览器没有触发 NavigationStarting / NavigationCompleted 也能结束本次任务。
        try
        {
            using var deferral = args.GetDeferral();
            await Dispatcher.Yield(DispatcherPriority.Normal);
            if (leave && foreground && owner!.IsEnabled && ConfirmLeave?.Invoke() == true)
            {
                if (pending == navigation) args.Accept();
                return;
            }
            if (!leave && interactive && args.Kind is CoreWebView2ScriptDialogKind.Alert or CoreWebView2ScriptDialogKind.Confirm)
            {
                var question = args.Kind == CoreWebView2ScriptDialogKind.Confirm;
                var answer = System.Windows.MessageBox.Show(owner!, args.Message, "网页提示",
                    question ? System.Windows.MessageBoxButton.YesNo : System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information, question ? System.Windows.MessageBoxResult.No : System.Windows.MessageBoxResult.OK);
                if (answer == System.Windows.MessageBoxResult.Yes) args.Accept();
                return;
            }
            if (pending != navigation) return;
            var error = new SiteException(Problem.MissingElement, leave
                ? "网页有未发送的内容，已保留原页面。请到账号管理检查后再核对。"
                : "网页弹出提示，已停止，请在账号管理中检查。");
            if (!leave) dialogError = error;
            if (pending != null)
            {
                navigating = false;
                pending.TrySetException(error);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning("网页提示处理异常 {Type}", ex.GetType().Name);
            pending?.TrySetException(new SiteException(Problem.Browser, "无法处理网页提示，已停止。"));
        }
    }

    private static bool Allowed(string link) => Uri.TryCreate(link, UriKind.Absolute, out var u)
        && u.Scheme == "https" && u.UserInfo.Length == 0 && u.IsDefaultPort
        && (u.IdnHost == "baidu.com" || u.IdnHost.EndsWith(".baidu.com", StringComparison.Ordinal));

    private Task<T> Dispatch<T>(Func<Task<T>> action, CancellationToken token) =>
        UI.InvokeAsync(action, DispatcherPriority.Normal, token).Task.Unwrap();

    public Task NavigateAsync(Uri location, CancellationToken token) => Dispatch(async () =>
    {
        if (!TiebaService.IsTieba(location)) throw new SiteException(Problem.Layout, "导航地址不受支持。");
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? id = null;
        void Start(object? s, CoreWebView2NavigationStartingEventArgs e) => id ??= e.NavigationId;
        void End(object? s, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (id != e.NavigationId) return;
            if (blocked != null && e.HttpStatusCode is 403 or 429)
                completed.TrySetException(new SiteException(Problem.Restricted, blocked));
            else if (!e.IsSuccess || e.HttpStatusCode >= 400)
                completed.TrySetException(new SiteException(e.HttpStatusCode is >=400 and <500
                    ? Problem.Layout : Problem.Network, "网页未能加载，请检查网络或页面地址。"));
            else completed.TrySetResult();
        }
        var core = Web;
        navigation = completed;
        dialogError = null;
        core.NavigationStarting += Start;
        core.NavigationCompleted += End;
        try
        {
            token.ThrowIfCancellationRequested();
            core.Navigate(location.AbsoluteUri);
            // 等待目标页主文档与当前账号的关键区域，避免被无关资源拖到超时。
            var thread = Operations.CanonicalPost(location.AbsoluteUri) != null;
            if (location == TiebaService.Home || location.AbsolutePath == "/f" || thread)
            {
                var attempts = thread ? 40 : location.AbsolutePath == "/f" ? 24 : 10;
                for (var attempt = 0; attempt < attempts && !completed.Task.IsCompleted; attempt++)
                {
                    await Task.WhenAny(completed.Task, Task.Delay(500, token));
                    token.ThrowIfCancellationRequested();
                    if (completed.Task.IsCompleted || id == null || id != lastNavigation || blocked != null ||
                        !Uri.TryCreate(core.Source, UriKind.Absolute, out var current) || current != location) continue;
                    var ready = await core.ExecuteScriptAsync("""
                      location.origin==='https://tieba.baidu.com' &&
                      performance.getEntriesByType('navigation')[0]?.responseStatus===200 &&
                      document.readyState!=='loading' &&
                      (location.pathname==='/' &&
                       document.querySelector('.top-nav-bar .user-or-login')?.innerText.trim()==='登录' &&
                       !document.querySelector('.top-nav-bar .user-or-login img.user-avatar') ? 'login' :
                      !!document.querySelector('.top-nav-bar .user-or-login img.user-avatar') &&
                      (!!document.querySelector('.left-nav-wrapper .main a.menu-item[href*="/home/main"]') ||
                       !!document.querySelector('.top-nav-bar img.left-bar')?.getClientRects().length) &&
                      (location.pathname==='/' || (location.pathname.startsWith('/p/') ?
                        !!document.querySelector('.center-content .image-text .pc-pb-title .pb-title') &&
                        !!document.querySelector('.enter-forum-wrapper a.forum-info-left') :
                        location.pathname==='/f' &&
                        !!document.querySelector('.head-container .forum-desc .forum-name') &&
                        !!document.querySelector('.head-container .forum-operate .follow-sign') &&
                        !!document.querySelector('.frs-sidebar .bar-content .progress-text'))))
                      """).WaitAsync(TimeSpan.FromSeconds(3), token);
                    // 新版首页未登录时没有头像。给登录态异步恢复留出时间，再由可见节点确认。
                    if ((ready == "true" || ready == "\"login\"" && attempt >= 6) && id == lastNavigation && blocked == null)
                    {
                        navigating = false;
                        completed.TrySetResult();
                    }
                }
            }
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(thread ? 8 : 25), token);
            await Task.Delay(750, token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            core.Stop();
            throw;
        }
        finally { navigation = null; core.NavigationStarting -= Start; core.NavigationCompleted -= End; }
        return true;
    }, token);

    public Task<Document> ReadAsync(CancellationToken token) => Dispatch(async () =>
    {
        token.ThrowIfCancellationRequested();
        if (dialogError != null) throw dialogError;
        if (blocked != null) throw new SiteException(blocked.Contains("连接") ? Problem.Network : Problem.Restricted, blocked);
        if (navigating) throw new SiteException(Problem.Layout, "网页仍在加载，请稍后重新检测。");
        var uri = new Uri(Web.Source);
        if (!TiebaService.IsTieba(uri)) return new Document(uri, "");
        var generation = lastNavigation;
        void CheckPage()
        {
            token.ThrowIfCancellationRequested();
            if (generation != lastNavigation || navigating || blocked != null || new Uri(Web.Source) != uri)
                throw new SiteException(Problem.Layout, "页面已变化，请重新确认。");
        }
        for (int attempt = 0; ; attempt++)
        {
            CheckPage();
            var json = await Web.ExecuteScriptAsync(Snapshot).WaitAsync(TimeSpan.FromSeconds(8), token);
            CheckPage();
            // 数字仅表示当前页面处于折叠布局，不能作为登录证据。调整后重新读取可见节点。
            if (!int.TryParse(json, out var width) || width <= 0)
            {
                var html = await Task.Run(() => JsonSerializer.Deserialize<string>(json), token);
                return new Document(uri, html ?? throw new SiteException(Problem.Layout, "无法识别页面，待适配。"));
            }
            if (attempt == 0 && width < DesktopWidth)
            {
                var host = view!;
                host.ZoomFactor = Math.Clamp(host.ZoomFactor * width / DesktopWidth, 0.35, 1.0);
            }
            if (attempt >= 5) return new Document(uri, "");
            await Task.Delay(200, token);
        }
    }, token);

    public Task<bool> ExpandFollowedAsync(CancellationToken token) => Dispatch(async () =>
    {
        if (navigating || blocked != null) return false;
        var result = await Web.ExecuteScriptAsync("""
          (() => {
            if(location.origin!=='https://tieba.baidu.com'||document.querySelector('[role=dialog],.captcha,.verify-wrap'))return false;
            const controls=[...document.querySelectorAll('.left-nav-wrapper .list-container-wrapper-nav')]
              .filter(s=>s.querySelector('.list-title')?.innerText.trim()==='我关注的吧')
              .map(s=>s.querySelector('div.list-load-more'))
              .filter(b=>b?.getClientRects().length && b.innerText.trim()==='展开全部');
            if(controls.length!==1)return false;
            controls[0].click();
            return true;
          })()
          """).WaitAsync(TimeSpan.FromSeconds(8),token);
        return result == "true";
    },token);

    public Task ClearAsync(CancellationToken token) => Dispatch(async () =>
    {
        token.ThrowIfCancellationRequested();
        Web.Stop();
        Web.Navigate("about:blank");
        await Web.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllProfile)
            .WaitAsync(TimeSpan.FromSeconds(30), token);
        return true;
    }, token);

    // 只投影可见的业务节点，不取表单值、脚本、Cookie 或原始链接查询串。
    private const string Snapshot = """
    (() => {
      if (location.origin !== 'https://tieba.baidu.com') return null;
      const visible = e => e.getClientRects().length && getComputedStyle(e).visibility === 'visible';
      const out = document.implementation.createHTMLDocument('');
      if (/安全验证|访问受限|访问太频繁/.test(document.title) ||
          [...document.querySelectorAll('iframe,[role=dialog],.dialog,.tang-popup,.error,.error_text,.toast,.verify-wrap,.captcha')].some(e =>
          visible(e) && (/captcha|verify/.test(e.src || '') || /验证码|安全验证|操作频繁|访问受限|已被禁言|禁止回复|没有权限|帖子已关闭|无权操作|帖子不存在|已被删除/.test(e.innerText)))) {
          out.body.setAttribute('data-ta-blocked','1');
          return out.documentElement.outerHTML;
      }
      if ([...document.querySelectorAll('a,button,.top-nav-bar .user-or-login')].some(e=>visible(e) && e.innerText.trim()==='登录' && e.getBoundingClientRect().top < 180))
          out.body.setAttribute('data-ta-login','1');
      let budget=24000;
      if (/^\/p\/\d+\/?$/.test(location.pathname)) {
        const editors=[...document.querySelectorAll('#ueditor_replace[contenteditable=true],.poster_body [contenteditable=true]')].filter(visible);
        const buttons=[...document.querySelectorAll('.poster_body .poster_submit,#tb_rich_poster_container .poster_submit')].filter(e=>visible(e) && ['发表','发表回复'].includes(e.innerText.trim()));
        if(editors.length===1 && !editors[0].innerText.trim() && buttons.length===1) out.body.setAttribute('data-ta-editor','1');
        if([...document.querySelectorAll('.poster_body,.pc-pb-reply-box,.error,.p_postlist .notice,.thread-notice,.pb_content .tip')].some(e=>visible(e) && /帖子已关闭|禁止回复|禁言|无权|没有权限|已被删除|验证码|无法回复/.test(e.innerText)))
          out.body.setAttribute('data-ta-blocked','1');
      }
      function copy(e, p){
        if (--budget < 0) throw new Error();
        if(e.nodeType === 3) { p.append(e.textContent.slice(0,5001)); return; }
        if(e.nodeType !== 1 || e.matches('script,style,form,input,textarea,select,img,svg,iframe,[contenteditable=true]') || !visible(e)) return;
        if(e.localName==='br'){p.append('\n');return;}
        const x=out.createElement(e.localName);
        if(e.id && /^[\w-]{1,50}$/.test(e.id)) x.id=e.id;
        if(typeof e.className==='string') x.className=e.className.slice(0,200);
        if(e.matches('a[href]')){
          try {
            const u=new URL(e.href);
            if(u.origin===location.origin && /^\/(?:f$|p\/\d+|home\/|i\/)/.test(u.pathname)){
              const q=new URLSearchParams();
              for(const key of ['kw','pn','page','ie','type']) if(u.searchParams.has(key)) q.set(key,u.searchParams.get(key));
              x.setAttribute('href',u.pathname+(q.size?'?'+q:''));
            }
          } catch { /* 无效链接不参与导航 */ }
        }
        p.append(x);
        for(const child of e.childNodes) copy(child,x);
      }
      function readLevel(root) {
        const icon = root?.querySelector('.level-icon use');
        if (!icon || !visible(icon)) return null;
        return /^#level_(\d{1,2})$/.exec(icon.href?.baseVal || '')?.[1] ?? null;
      }
      function projectForum() {
        if (location.pathname !== '/f') return;
        const headings = [...document.querySelectorAll('.head-container .forum-desc .forum-name')].filter(visible);
        if (!headings.length) return;
        const header = headings[0].closest('.head-container');
        const panel = out.createElement('section');
        panel.className = 'ta-forum';
        out.body.append(panel);
        if (headings.length !== 1) return;
        panel.setAttribute('data-name', headings[0].innerText.trim());
        if ([...header.querySelectorAll('.forum-operate button,.forum-operate [role=button],.forum-operate .operate-btn')]
          .some(e=>visible(e) && /^\+?关注$/.test(e.innerText.replace(/\s/g,''))))
          panel.setAttribute('data-ta-unfollowed','1');
        const signs = [...header.querySelectorAll('.forum-operate .follow-sign')].filter(visible);
        if (signs.length === 1) {
          const button = signs[0];
          const label = button.innerText.trim();
          if (label !== '签到' || !button.closest('[disabled],[aria-disabled=true],.disabled'))
            panel.setAttribute('data-sign', label);
        }
        const cards = [...document.querySelectorAll('.frs-sidebar .bar-content .my-card')].filter(visible);
        if (cards.length !== 1) return;
        const level = readLevel(cards[0]);
        if (level) panel.setAttribute('data-level', level);
        const progress = [...cards[0].closest('.bar-content').querySelectorAll('.progress .progress-text')].filter(visible);
        if (progress.length === 1) panel.setAttribute('data-progress', progress[0].innerText.trim());
      }
      projectForum();
      const avatar=[...document.querySelectorAll('.top-nav-bar .user-or-login img.user-avatar')].some(visible);
      if(avatar && !out.body.hasAttribute('data-ta-login')){
        const me=[...document.querySelectorAll('.left-nav-wrapper .main a.menu-item')].filter(a=>visible(a) && a.innerText.trim()==='我的' &&
          a.origin===location.origin && a.pathname==='/home/main');
        if(!me.length && [...document.querySelectorAll('.top-nav-bar img.left-bar')].some(visible) &&
           !document.querySelector('[role=dialog],.captcha,.verify-wrap')) return innerWidth;
        const id=me.length===1 && new URL(me[0].href).searchParams.get('id');
        if(id && id.length<=180){
          const nav=me[0].closest('.left-nav-wrapper');
          out.body.setAttribute('data-ta-profile',id);
          if (/^\/p\/\d+\/?$/.test(location.pathname)) {
            const shown=s=>[...document.querySelectorAll(s)].filter(visible);
            const titles=shown('.center-content .image-text .pc-pb-title .pb-title');
            const forums=shown('.enter-forum-wrapper a.forum-info-left');
            if(titles.length===1 && forums.length===1 && forums[0].origin===location.origin && forums[0].pathname==='/f'){
              const kw=new URL(forums[0].href).searchParams.get('kw');
              if(kw)out.body.setAttribute('data-ta-forum',kw);
              out.body.setAttribute('data-ta-title',titles[0].innerText.trim());
              const root='.center-content .image-text .pc-pb-reply-box';
              if(shown(root).length===1 && shown(root+' .reply-input .box').length===1)
                out.body.setAttribute('data-ta-editor','collapsed');
              const sort=shown('.sub-tab-container .sub-tab-item').filter(e=>e.innerText.trim()==='倒序');
              if(sort.length===1)out.body.dataset.taSort=sort[0].classList.contains('sub-tab-item-active')?'newest':'other';
              const floors=shown('.pb-comment-item');
              out.body.dataset.taCount=String(floors.length);
              function projectMine(item,kind){
                const authors=[...item.querySelectorAll(':scope > .head-line a.name-info-link')].filter(visible);
                const author=authors[0];
                const body=item.querySelector(':scope > .comment-content > .pb-rich-text');
                if(authors.length!==1 || author.origin!==location.origin || author.pathname!=='/home/main' ||
                   new URL(author.href).searchParams.get('id')!==id || !body || !visible(body))return null;
                const own=out.createElement('p');
                own.className=kind;
                own.textContent=body.innerText.trim();
                out.body.append(own);
                return own;
              }
              for(const item of floors){
                const own=projectMine(item,'ta-own-reply');
                if(!own || !/^[1-9]\d*$/.test(item.dataset.id))continue;
                own.dataset.floor=item.dataset.id;
                const buttons=[...item.querySelectorAll(':scope > .comment-content > .pc-pb-comments-desc .reply-container')].filter(visible);
                if(buttons.length===1)own.dataset.canReply='yes';
                for(const child of item.querySelectorAll('.lzl-wrapper .pb-lzl-item')){
                  if(!visible(child) || child.closest('.pb-comment-item')!==item)continue;
                  const mine=projectMine(child,'ta-child');
                  if(mine)mine.dataset.parent=item.dataset.id;
                }
              }
              return out.documentElement.outerHTML;
            }
          }
          const sections=[...nav.querySelectorAll('.list-container-wrapper-nav')].filter(s=>
            visible(s) && s.querySelector('.list-title')?.innerText.trim()==='我关注的吧');
          if(sections.length===1){
            const box=sections[0];
            const list=out.createElement('ul');
            list.className='follow-forums';
            for(const a of box.querySelectorAll('.list-wrapper .list-item a.forum-card-wrapper')){
              if(!visible(a))continue;
              const item=out.createElement('li');
              const level=readLevel(a);
              if(level) item.setAttribute('data-level',level);
              copy(a,item);
              list.append(item);
            }
            const more=box.querySelector('.list-load-more');
            if(more && visible(more))list.setAttribute('data-ta-more',more.innerText.trim());
            out.body.append(list);
          }
          if(location.pathname==='/')return out.documentElement.outerHTML;
        }
      }
      const roots='#userbar,.u_menu,.userbar,.user-info,header,.u_login,#sign_mod,.sign_mod_bright,.card_title,.card_title_fname,.forum-name,.forum_name,.forum-header,.forum_table,.follow-forums,.forum-list,.like_forum,.u-f-item,table,.pagination,.pagination-default,.pager,.post-title,.core_title,.core_title_txt,.p_postlist,.l_posts_num,.editor-message,.toast,[role=alert],.dialog,.error_text,.sign_title,.exp-value,.user-experience,h1,h2,h3';
      for(const e of document.querySelectorAll(roots))
         if(!e.parentElement?.closest(roots)) copy(e,out.body);
      for(const a of document.querySelectorAll('a[href]'))
         if(visible(a) && ['我关注的吧','关注的吧','我喜欢的吧','我的贴吧','下一页','下页','上一页','上页'].includes(a.innerText.trim()) && !a.closest(roots)) copy(a,out.body);
      return out.documentElement.outerHTML;
    })()
    """;
}
