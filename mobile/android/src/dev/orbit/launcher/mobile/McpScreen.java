package dev.orbit.launcher.mobile;

import android.app.Dialog;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.os.PersistableBundle;
import android.text.InputFilter;
import android.text.InputType;
import android.text.TextUtils;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowManager;
import android.view.inputmethod.InputMethodManager;
import android.widget.BaseAdapter;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ListView;
import android.widget.TextView;
import android.widget.Toast;

import java.util.ArrayList;
import java.util.List;

/** A separate account surface. Dismissing it returns to the ordinary inbox
 * without changing either account's selection, unread counts or drafts. */
final class McpScreen {
    private final MainActivity host;
    private final MobileAppearance look;
    private final McpAccount account;
    private final String scope;
    private Dialog window;
    private OrbitSheet options;
    private TextView title, detail, back, empty, send, emptyTitle;
    private View mark;
    private LinearLayout composer;
    private EditText input;
    private ListView list;
    private Rows rows;
    private McpAccount.Peer selected;
    private String displayedTicket = "";
    private int version = -1;
    private boolean closed;

    McpScreen(MainActivity host, McpAccount account) {
        this.host = host;
        this.look = host.connectionTheme();
        this.account = account;
        this.scope = account.scope();
    }

    private boolean current() {
        return !closed && !host.isFinishing() && !host.isDestroyed() && scope.equals(account.scope());
    }

    void open() {
        if (account.enabled()) inbox();
        else settings();
    }

    boolean closed() { return closed; }

    void close() {
        if (closed) return;
        closed = true;
        if (options != null) options.dismiss();
        if (window != null) window.dismiss();
    }

    private void notice(String text) {
        if (!text.isEmpty() && current()) Toast.makeText(host, text, Toast.LENGTH_LONG).show();
    }

    private void settings() {
        if (!current()) return;
        boolean on = account.enabled(), api = !account.endpoint().isEmpty();
        var menu = new OrbitSheet.Builder(host).setTitle("Профиль MCP");
        menu.setMessage(account.available() ?
                "Отдельные чаты в сети «" + account.networkName() + "». Писать можно только участникам, которые тоже включили MCP. При выключении профиля или выходе из сети переписка и черновики удаляются." :
                "Сначала откройте сеть Orbit и подтвердите участие. Профиль MCP работает только в выбранной сети.");
        var toggle = menu.toggle("Профиль MCP", on);
        toggle.setEnabled(account.available());
        if (!account.available()) {
            menu.add("Открыть сети", OrbitSymbol.NETWORK, host::openNetworks);
        } else toggle.setOnCheckedChangeListener((control, value) -> {
            if (!current() || !control.isEnabled()) return;
            control.setEnabled(false);
            account.enable(value, error -> {
                if (!current() || !control.isAttachedToWindow()) return;
                menu.dismiss();
                if (!error.isEmpty()) { notice(error); settings(); return; }
                if (value) inbox(); else close();
            });
        });
        if (on) {
            menu.divider();
            var access = menu.toggle("Доступ для локальных ботов", api);
            var info = host.label("По ключу приложения на этом устройстве смогут читать чаты MCP и писать от вашего имени. Указания из сообщений требуют проверки. Отключение доступа отзывает ключ.",
                    13, MainActivity.MUTED, false);
            info.setPadding(host.dp(8),0,host.dp(8),0);
            menu.setView(info);
            access.setOnCheckedChangeListener((control, value) -> {
                if (!current() || !control.isEnabled()) return;
                control.setEnabled(false);
                toggle.setEnabled(false);
                account.api(value, error -> {
                    if (!current() || !control.isAttachedToWindow()) return;
                    menu.dismiss();
                    notice(error);
                    settings();
                });
            });
            if (api) {
                String address = account.endpoint();
                menu.row("Скопировать адрес", OrbitSymbol.COPY, address).setOnClickListener(v -> {
                    if (current() && address.equals(account.endpoint())) OrbitSheet.copy(host, "MCP", address);
                });
                menu.row("Скопировать ключ", OrbitSymbol.CODE, "Authorization · Bearer").setOnClickListener(v -> {
                    if (!current() || !address.equals(account.endpoint())) return;
                    v.setEnabled(false);
                    account.token((error, key) -> {
                        v.setEnabled(true);
                        if (!current() || !v.hasWindowFocus() || options == null || !options.isShowing()) return;
                        if (!error.isEmpty()) { notice(error); return; }
                        copyKey(key);
                    });
                });
            }
        }
        options = menu.show();
    }

    private void copyKey(String key) {
        var clipboard = host.getSystemService(ClipboardManager.class);
        if (clipboard == null) { notice("Буфер обмена недоступен."); return; }
        try {
            var clip = ClipData.newPlainText("Ключ MCP", key);
            var extras = new PersistableBundle();
            extras.putBoolean("android.content.extra.IS_SENSITIVE", true);
            clip.getDescription().setExtras(extras);
            clipboard.setPrimaryClip(clip);
            if (android.os.Build.VERSION.SDK_INT < 33) notice("Ключ MCP скопирован.");
        } catch (RuntimeException failed) { notice("Не удалось скопировать ключ."); }
    }

    private TextView headerLabel(int size, boolean bold) {
        var line = host.label("", size, MainActivity.PAPER, bold);
        line.setTextColor(bold ? look.headerText() : look.headerMuted());
        line.setSingleLine(true);
        line.setEllipsize(TextUtils.TruncateAt.END);
        return line;
    }

    private void inbox() {
        if (!current() || !account.enabled() || window != null) return;
        window = new Dialog(host, android.R.style.Theme_Material_NoActionBar) {
            @Override public void onBackPressed() { leave(); }
            @Override public void onWindowFocusChanged(boolean focused) {
                super.onWindowFocusChanged(focused);
                if (focused && current()) account.read(selected);
            }
        };
        window.setOnDismissListener(d -> closed = true);
        var decor = window.getWindow();
        decor.setStatusBarColor(look.background);
        decor.setNavigationBarColor(look.background);
        decor.setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE);
        if ((host.getWindow().getAttributes().flags & WindowManager.LayoutParams.FLAG_SECURE) != 0)
            decor.addFlags(WindowManager.LayoutParams.FLAG_SECURE);
        var root = host.column();
        root.setBackgroundColor(look.background);
        root.setPadding(host.dp(13),host.dp(10),host.dp(13),host.dp(10));
        var header = new LinearLayout(host);
        header.setGravity(Gravity.CENTER_VERTICAL);
        back = host.button("‹", false, v -> leave());
        header.addView(back, host.dp(46), host.dp(46));
        var names = host.column();
        names.setPadding(host.dp(12),0,host.dp(6),0);
        title = headerLabel(19,true);
        detail = headerLabel(13,false);
        host.add(names,title,0);
        host.add(names,detail,3);
        header.addView(names,new LinearLayout.LayoutParams(0,-2,1));
        var config = host.button("⋯",false,v -> settings());
        config.setContentDescription("Настройки профиля MCP");
        header.addView(config,host.dp(46),host.dp(46));
        host.add(root,header,0);

        list = new ListView(host);
        list.setSelector(android.R.color.transparent);
        list.setDivider(null);
        list.setClipToPadding(false);
        list.setPadding(0,host.dp(9),0,host.dp(9));
        list.setOnItemClickListener((parent, view, index, id) -> {
            if (view.getTag() instanceof McpAccount.Peer) {
                var peer = (McpAccount.Peer)view.getTag();
                if (account.current(peer)) choose(peer);
            }
        });
        root.addView(list,new LinearLayout.LayoutParams(-1,0,1));
        var scroll = new android.widget.ScrollView(host);
        scroll.setFillViewport(true);
        var intro = host.column();
        intro.setGravity(Gravity.CENTER);
        intro.setPadding(host.dp(18), host.dp(12), host.dp(18), host.dp(12));
        mark = MobileConnections.mcpMark(host, look);
        intro.addView(mark, new LinearLayout.LayoutParams(-1, host.dp(120)));
        emptyTitle = host.label("Канал открыт", 21, MainActivity.PAPER, true);
        emptyTitle.setTextColor(look.headerText());
        emptyTitle.setGravity(Gravity.CENTER);
        host.add(intro, emptyTitle, 8);
        empty = host.label("",15,MainActivity.MUTED,false);
        empty.setTextColor(look.headerMuted());
        empty.setGravity(Gravity.CENTER);
        empty.setMaxWidth(host.dp(330));
        var copy = new LinearLayout.LayoutParams(-2,-2);
        copy.topMargin = host.dp(7);
        intro.addView(empty, copy);
        scroll.addView(intro);
        root.addView(scroll,new LinearLayout.LayoutParams(-1,0,1));
        list.setEmptyView(scroll);
        composer = new LinearLayout(host);
        composer.setGravity(Gravity.CENTER_VERTICAL);
        input = new EditText(host);
        OrbitSheet.styleInput(host,input);
        input.setHint("Сообщение MCP");
        input.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_MULTI_LINE | InputType.TYPE_TEXT_FLAG_CAP_SENTENCES);
        input.setMaxLines(4);
        input.setSaveEnabled(false);
        input.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO);
        input.setImeOptions(android.view.inputmethod.EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING);
        input.setFilters(new InputFilter[] { new InputFilter.LengthFilter(1000) });
        host.watch(input,text -> {
            if (account.current(selected)) selected.draft = text;
            updateSend();
        });
        composer.addView(input,new LinearLayout.LayoutParams(0,-2,1));
        send = host.button("↑",true,v -> submit());
        send.setContentDescription("Отправить в MCP");
        send.setTextSize(host.sp(20));
        var button = new LinearLayout.LayoutParams(host.dp(48),host.dp(48));
        button.leftMargin = host.dp(8);
        composer.addView(send,button);
        host.add(root,composer,3);
        window.setContentView(root);
        window.show();
        choose(null);
    }

    private void leave() {
        if (selected == null) close();
        else {
            var keyboard = host.getSystemService(InputMethodManager.class);
            if (keyboard != null) keyboard.hideSoftInputFromWindow(input.getWindowToken(),0);
            choose(null);
        }
    }

    private void choose(McpAccount.Peer peer) {
        selected = peer;
        account.read(peer);
        boolean chat = peer != null;
        mark.setVisibility(chat ? View.GONE : View.VISIBLE);
        emptyTitle.setVisibility(chat ? View.GONE : View.VISIBLE);
        back.setContentDescription(chat ? "К чатам MCP" : "Вернуться к обычным чатам");
        composer.setVisibility(chat ? View.VISIBLE : View.GONE);
        input.setText(chat ? peer.draft : "");
        input.setSelection(input.length());
        input.clearFocus();
        list.setStackFromBottom(chat);
        rows = new Rows();
        list.setAdapter(rows);
        version = -1;
        refresh();
    }

    void refresh() {
        if (!current()) { close(); return; }
        if (window == null || !window.isShowing()) {
            if (options == null || !options.isShowing()) close();
            return;
        }
        if (!account.enabled()) { close(); return; }
        if (selected != null && !account.current(selected)) { choose(null); return; }
        if (selected != null && window.getWindow().getDecorView().hasWindowFocus()) account.read(selected);
        if (version == account.version) return;
        version = account.version;
        boolean chat = selected != null;
        boolean bottom = list.getLastVisiblePosition() >= list.getCount() - 2;
        rows.peers = chat ? new ArrayList<>() : account.roster();
        rows.notifyDataSetChanged();
        if (chat && bottom) list.setSelection(Math.max(0, rows.getCount()-1));
        displayedTicket = chat ? selected.ticket : "";
        if (chat) {
            title.setText(selected.name);
            detail.setText(selected.online() ? "MCP  ·  В сети" : "MCP  ·  Не в сети");
            empty.setText(selected.online() ? "Начните переписку в MCP" : "Собеседник пока не подключён к MCP.");
        } else {
            title.setText("Профиль MCP");
            String name = account.alias();
            detail.setText(name.isEmpty() ? account.networkName() : name + "  ·  " + account.networkName());
            empty.setText("Включите профиль MCP на втором устройстве в этой сети. Здесь появится собеседник.");
        }
        updateSend();
    }

    private void updateSend() {
        boolean ok = current() && account.current(selected) && !selected.sending && selected.online() &&
                displayedTicket.equals(selected.ticket) && !selected.draft.trim().isEmpty();
        send.setEnabled(ok);
        send.setAlpha(ok ? 1f : .45f);
    }

    private void submit() {
        var peer = selected;
        if (!current() || !account.current(peer)) return;
        account.send(peer,displayedTicket,error -> {
            if (!current() || selected != peer) return;
            if (peer.draft.isEmpty()) input.setText("");
            notice(error);
            updateSend();
        });
        updateSend();
    }

    private final class Rows extends BaseAdapter {
        List<McpAccount.Peer> peers = new ArrayList<>();
        @Override public int getCount() { return selected == null ? peers.size() : selected.lines.size(); }
        @Override public Object getItem(int i) { return selected == null ? peers.get(i) : selected.lines.get(i); }
        @Override public long getItemId(int i) { return i; }
        @Override public View getView(int i, View reuse, ViewGroup parent) {
            if (selected != null) {
                var line = selected.lines.get(i);
                var wrap = new LinearLayout(host);
                wrap.setGravity(line.self ? Gravity.END : Gravity.START);
                wrap.setPadding(line.self ? host.dp(36) : 0,host.dp(3),line.self ? 0 : host.dp(36),host.dp(3));
                var text = host.label(line.text,16,MainActivity.PAPER,false);
                text.setTextIsSelectable(true);
                text.setBackground(MobileConnections.glass(host,look,16,line.self));
                text.setPadding(host.dp(14),host.dp(10),host.dp(14),host.dp(10));
                wrap.addView(text,-2,-2);
                return wrap;
            }
            var peer = peers.get(i);
            var row = new LinearLayout(host);
            row.setTag(peer);
            row.setPadding(0,host.dp(4),0,host.dp(4));
            var body = new LinearLayout(host);
            body.setGravity(Gravity.CENTER_VERTICAL);
            body.setPadding(host.dp(14),host.dp(13),host.dp(14),host.dp(13));
            body.setBackground(MobileConnections.glass(host,look,18,false));
            var icon = new OrbitSymbol(host,OrbitSymbol.PERSON,peer.online() ? look.accentOn(look.surface) : look.panelMuted());
            body.addView(icon,host.dp(26),host.dp(26));
            var labels = host.column();
            labels.setPadding(host.dp(12),0,host.dp(6),0);
            var name = host.label(peer.name,16,MainActivity.PAPER,true);
            name.setSingleLine(true);
            name.setEllipsize(TextUtils.TruncateAt.END);
            host.add(labels,name,0);
            var state = host.label((peer.online() ? "В сети" : "Не в сети") + "  ·  " +
                    NetworkActivity.tag(peer.id),13,peer.online() ? MainActivity.MINT : MainActivity.MUTED,false);
            host.add(labels,state,3);
            body.addView(labels,new LinearLayout.LayoutParams(0,-2,1));
            if (peer.unread > 0) body.addView(host.label(String.valueOf(peer.unread),15,MainActivity.MINT,true));
            body.addView(new OrbitSymbol(host,OrbitSymbol.NEXT,look.panelMuted()),host.dp(22),host.dp(22));
            row.addView(body,-1,-2);
            return row;
        }
    }
}
