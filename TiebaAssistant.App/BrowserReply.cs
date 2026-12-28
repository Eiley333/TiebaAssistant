using System.Text.Json;
using TiebaAssistant.Core;

namespace TiebaAssistant.App;

public sealed partial class BrowserService
{
    public Task<bool> ClickReplyAsync(string display, Post post, CancellationToken token) =>
        ActAsync(display, "const url=" + JsonSerializer.Serialize(post.Url) + ",draft=" +
            JsonSerializer.Serialize(post.Draft.ReplaceLineEndings("\n")) + ";" + """
            if(location.origin+location.pathname!==url) return false;
            const editors=all('#ueditor_replace[contenteditable=true],.poster_body [contenteditable=true]');
            const buttons=all('.poster_body .poster_submit,#tb_rich_poster_container .poster_submit')
               .filter(e=>['发表','发表回复'].includes(text(e)));
            if(editors.length!==1 || buttons.length!==1 || text(editors[0]) || buttons[0].disabled ||
               buttons[0].getAttribute('aria-disabled')==='true') return false;
            const editor=editors[0];
            editor.focus();
            editor.innerText=draft;
            editor.dispatchEvent(new InputEvent('input',{bubbles:true,inputType:'insertText',data:draft}));
            if(text(editor)!==draft || !buttons[0].isConnected || !shown(buttons[0]) ||
               location.origin+location.pathname!==url || all('[role=dialog],.dialog,.verify-wrap,.captcha').length) return false;
            buttons[0].click();
            return true;
            """, token);
}
