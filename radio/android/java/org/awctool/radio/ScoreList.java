package org.awctool.radio;

import android.app.Activity;
import android.content.res.ColorStateList;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.AbsListView;
import android.widget.BaseAdapter;
import android.widget.FrameLayout;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ListView;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.TextView;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * The score tab: the groups of the score, then the sub groups of one (a mission, an area), then the pieces of one sub
 * group. A search field over them looks through the whole score; what it finds takes their place while it holds words.
 * A piece that is tapped plays, and the group goes on from there.
 */
final class ScoreList extends LinearLayout {
    private static final int SUB_HITS = 8;

    interface Actions {
        /** Show a group and one of its sub groups; null for the level above. */
        void show(String group, String sub);

        void searched(String words);

        void play(String group, int piece);
    }

    /** The views of one line that change while the score is heard. */
    private static final class Row {
        int from, to;                       // the pieces of the group that the line stands for
        View view;
        TextView title;
        ImageView mark;
        Ui.EqView eq;
        ProgressBar spinner;
    }

    /** A line of what a search found: a heading, a hint, a sub group or a piece. */
    private static final class Hit {
        String heading, hint;
        ScoreSearch.Sub sub;
        ScoreSearch.Piece piece;
    }

    private final Activity activity;
    private final Actions actions;
    private final LinearLayout box;
    private final ScrollView browse;
    private SearchField search;                         // null while there is no score
    private ListView results;
    private final Hits adapter = new Hits();
    private final List<Hit> hits = new ArrayList<>();
    private ScoreSearch index;                          // made at the first search
    private String words;
    private String onGroup = "", onTitle = "";          // what is on: the group, the piece, and whether it is heard
    private int onPiece = -1;
    private boolean onPlaying, onMixing, rowsUpdated;
    private final List<Library.Station> scores;
    private final Library.Station open;                 // the group that is shown, or null
    private final String sub;                           // the sub group that is shown, or null
    private final List<Row> rows = new ArrayList<>();
    private final List<TextView> states = new ArrayList<>();
    private final List<View> cardSpinners = new ArrayList<>();

    ScoreList(Activity a, List<Library.Station> scores, Library.Station open, String sub, String words, Actions actions) {
        super(a);
        activity = a;
        this.actions = actions;
        this.scores = scores;
        this.open = open;
        this.sub = open == null ? null : sub;
        this.words = words == null ? "" : words;
        setOrientation(VERTICAL);
        browse = new ScrollView(a);
        browse.setVerticalScrollBarEnabled(false);
        browse.setVerticalFadingEdgeEnabled(true);
        browse.setFadingEdgeLength(dp(18));
        browse.setFillViewport(true);
        box = new LinearLayout(a);
        box.setOrientation(LinearLayout.VERTICAL);
        box.setPadding(dp(14), dp(2), dp(14), dp(20));
        browse.addView(box);
        if (!scores.isEmpty()) {
            search = new SearchField(a, R.string.score_search_hint, this.words, this::typed);
            search.addTo(this);
        }
        addView(browse, new LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));
        if (scores.isEmpty()) {
            empty();
        } else if (open == null) {
            for (Library.Station g : scores) box.addView(card(g, actions), row(8));
            TextView hint = Ui.text(a, a.getString(R.string.score_names), 13, Ui.MUTED);
            hint.setPadding(dp(6), dp(6), dp(6), 0);
            box.addView(hint, row(8));
        } else if (this.sub == null) {
            groups(open, actions);
        } else {
            pieces(open, this.sub, actions);
        }
        if (search != null) {
            results = new ListView(a);
            results.setDivider(null);
            results.setSelector(new ColorDrawable(Color.TRANSPARENT));
            results.setVerticalScrollBarEnabled(false);
            results.setVerticalFadingEdgeEnabled(true);
            results.setFadingEdgeLength(dp(18));
            results.setClipToPadding(false);
            results.setPadding(0, 0, 0, dp(16));
            results.setOnScrollListener(new AbsListView.OnScrollListener() {
                @Override
                public void onScrollStateChanged(AbsListView v, int state) {
                    if (state == SCROLL_STATE_TOUCH_SCROLL) search.keyboardAway();
                }

                @Override
                public void onScroll(AbsListView v, int first, int visible, int total) {
                }
            });
            find();
            results.setAdapter(adapter);
            addView(results, new LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));
        }
        update(null);
    }

    private void typed(String now) {
        words = now;
        actions.searched(now);
        find();
        adapter.notifyDataSetChanged();
        results.setSelection(0);
    }

    private int dp(float v) {
        return Ui.dp(activity, v);
    }

    private LinearLayout.LayoutParams row(int topDp) {
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        lp.topMargin = dp(topDp);
        return lp;
    }

    private void empty() {
        box.setGravity(Gravity.CENTER);
        ImageView note = new ImageView(activity);
        note.setImageResource(R.drawable.ic_score);
        note.setColorFilter(Ui.SUN);
        box.addView(note, new LinearLayout.LayoutParams(dp(72), dp(72)));
        TextView head = Ui.display(activity, activity.getString(R.string.score_empty_title), 28, Ui.TEXT);
        head.setIncludeFontPadding(true);
        head.setGravity(Gravity.CENTER);
        box.addView(head, row(20));
        TextView hint = Ui.text(activity, activity.getString(R.string.score_empty), 15, Ui.MUTED);
        hint.setGravity(Gravity.CENTER);
        hint.setLineSpacing(0, 1.15f);
        hint.setPadding(dp(16), 0, dp(16), 0);
        box.addView(hint, row(8));
    }

    private static double seconds(List<Schedule.Track> pieces, int from, int to) {
        double s = 0;
        for (int i = from; i < to; i++) s += pieces.get(i).sec;
        return s;
    }

    private String summary(Library.Station g, int from, int to) {
        int minutes = (int) Math.max(1, Math.round(seconds(g.songs, from, to) / 60));
        return activity.getResources().getQuantityString(R.plurals.score_summary, to - from, to - from, minutes);
    }

    private LinearLayout line(int radiusDp) {
        LinearLayout card = new LinearLayout(activity);
        card.setGravity(Gravity.CENTER_VERTICAL);
        card.setBackground(Ui.ripple(Ui.rounded(activity, Ui.SURFACE, radiusDp), Ui.rounded(activity, Color.WHITE, radiusDp)));
        card.setClickable(true);
        card.setFocusable(true);
        return card;
    }

    private View card(final Library.Station g, final Actions actions) {
        LinearLayout card = line(22);
        card.setPadding(dp(10), dp(10), dp(12), dp(10));
        String name = Ui.nameOf(activity, g);
        card.setContentDescription(name);
        FrameLayout logoBox = new FrameLayout(activity);
        logoBox.addView(Ui.logo(activity, Logos.get(g, 256), 16), new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
        FrameLayout spinWrap = new FrameLayout(activity);
        spinWrap.setBackground(Ui.rounded(activity, 0x88000000, 16));
        ProgressBar sp = new ProgressBar(activity);
        sp.setIndeterminate(true);
        sp.setIndeterminateTintList(ColorStateList.valueOf(Color.WHITE));
        spinWrap.addView(sp, new FrameLayout.LayoutParams(dp(36), dp(36), Gravity.CENTER));
        spinWrap.setVisibility(GONE);
        logoBox.addView(spinWrap, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
        cardSpinners.add(spinWrap);
        card.addView(logoBox, new LinearLayout.LayoutParams(dp(84), dp(84)));
        LinearLayout col = new LinearLayout(activity);
        col.setOrientation(LinearLayout.VERTICAL);
        col.setPadding(dp(14), 0, 0, 0);
        TextView title = Ui.strong(activity, name, 17, Ui.TEXT);
        title.setMaxLines(2);
        col.addView(title);
        TextView summary = Ui.text(activity, summary(g, 0, g.songs.size()), 13, Ui.MUTED);
        summary.setPadding(0, dp(3), 0, 0);
        col.addView(summary);
        TextView state = Ui.oneLine(Ui.strong(activity, "", 13, Logos.color(g).light));
        state.setPadding(0, dp(3), 0, 0);
        col.addView(state);
        states.add(state);
        card.addView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        card.setOnClickListener(v -> actions.show(g.name, null));
        return card;
    }

    private void back(String label, View.OnClickListener to) {
        LinearLayout back = new LinearLayout(activity);
        back.setGravity(Gravity.CENTER_VERTICAL);
        back.setMinimumHeight(dp(44));
        ImageView arrow = new ImageView(activity);
        arrow.setImageResource(R.drawable.ic_back);
        arrow.setColorFilter(Ui.SUN);
        back.addView(arrow, new LinearLayout.LayoutParams(dp(22), dp(22)));
        TextView t = Ui.strong(activity, label, 14, Ui.SUN);
        t.setPadding(dp(10), 0, 0, 0);
        back.addView(t);
        back.setBackground(Ui.ripple(null, new ColorDrawable(Color.WHITE)));
        back.setClickable(true);
        back.setFocusable(true);
        back.setOnClickListener(to);
        box.addView(back, row(0));
    }

    private void head(Library.Station g, String title, String below) {
        LinearLayout head = new LinearLayout(activity);
        head.setGravity(Gravity.CENTER_VERTICAL);
        head.addView(Ui.logo(activity, Logos.get(g, 256), 18), new LinearLayout.LayoutParams(dp(88), dp(88)));
        LinearLayout col = new LinearLayout(activity);
        col.setOrientation(LinearLayout.VERTICAL);
        col.setPadding(dp(16), 0, 0, 0);
        TextView name = Ui.display(activity, title, 26, Ui.TEXT);
        name.setIncludeFontPadding(true);
        name.setMaxLines(3);
        col.addView(name);
        col.addView(Ui.text(activity, below, 13, Ui.MUTED));
        head.addView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        box.addView(head, row(4));
    }

    /** The sub groups of a group, with a button that plays the whole group. */
    private void groups(final Library.Station g, final Actions actions) {
        back(activity.getString(R.string.tab_score), v -> actions.show(null, null));
        head(g, Ui.nameOf(activity, g), summary(g, 0, g.songs.size()));
        TextView all = Ui.button(activity, activity.getString(R.string.score_play_all), true);
        all.setOnClickListener(v -> actions.play(g.name, 0));
        box.addView(all, row(14));
        Map<String, int[]> subs = new LinkedHashMap<>();             // sub group -> its first and its end in the list
        for (int i = 0; i < g.songs.size(); i++) {
            String s = g.songs.get(i).artist;
            int[] span = subs.get(s);
            if (span == null) subs.put(s, new int[]{i, i + 1});
            else span[1] = i + 1;
        }
        boolean first = true;
        for (final Map.Entry<String, int[]> e : subs.entrySet()) {
            int from = e.getValue()[0], to = e.getValue()[1];
            View v = entry(g, e.getKey(), summary(g, from, to), from, to, R.drawable.ic_score);
            v.setOnClickListener(x -> actions.show(g.name, e.getKey()));
            box.addView(v, row(first ? 14 : 6));
            first = false;
        }
    }

    private void pieces(final Library.Station g, String name, final Actions actions) {
        back(Ui.nameOf(activity, g), v -> actions.show(g.name, null));
        int from = -1, to = 0;
        for (int i = 0; i < g.songs.size(); i++) {
            if (!g.songs.get(i).artist.equals(name)) continue;
            if (from < 0) from = i;
            to = i + 1;
        }
        if (from < 0) return;
        head(g, name, summary(g, from, to));
        for (int i = from; i < to; i++) {
            final int piece = i;
            View v = entry(g, g.songs.get(i).title, Ui.fmt(g.songs.get(i).sec), i, i + 1, R.drawable.ic_play);
            v.setOnClickListener(x -> actions.play(g.name, piece));
            box.addView(v, row(i == from ? 14 : 6));
        }
    }

    /** A line of the groups: marked while one of its pieces is on. */
    private View entry(Library.Station g, String title, String below, int from, int to, int icon) {
        Row r = made(g, title, below, from, to, icon);
        rows.add(r);
        return r.view;
    }

    /** One line of a list: a round mark (dancing bars while it plays), a title and a line below it. */
    private Row made(Library.Station g, String title, String below, int from, int to, int icon) {
        Row r = new Row();
        r.from = from;
        r.to = to;
        LinearLayout card = line(18);
        card.setPadding(dp(12), dp(8), dp(14), dp(8));
        card.setMinimumHeight(dp(60));
        FrameLayout mark = new FrameLayout(activity);
        mark.setBackground(Ui.circle(Ui.RAISED));
        r.mark = new ImageView(activity);
        r.mark.setImageResource(icon);
        r.mark.setColorFilter(Ui.TEXT);
        r.eq = new Ui.EqView(activity, Logos.color(g).light);
        r.spinner = new ProgressBar(activity);
        r.spinner.setIndeterminate(true);
        r.spinner.setIndeterminateTintList(ColorStateList.valueOf(Logos.color(g).light));
        r.spinner.setVisibility(GONE);
        mark.addView(r.mark, new FrameLayout.LayoutParams(dp(20), dp(20), Gravity.CENTER));
        mark.addView(r.eq, new FrameLayout.LayoutParams(dp(16), dp(14), Gravity.CENTER));
        mark.addView(r.spinner, new FrameLayout.LayoutParams(dp(22), dp(22), Gravity.CENTER));
        card.addView(mark, new LinearLayout.LayoutParams(dp(38), dp(38)));
        LinearLayout col = new LinearLayout(activity);
        col.setOrientation(LinearLayout.VERTICAL);
        col.setPadding(dp(14), 0, 0, 0);
        r.title = Ui.strong(activity, title, 15, Ui.TEXT);
        r.title.setMaxLines(2);
        col.addView(r.title);
        TextView info = Ui.oneLine(Ui.text(activity, below, 13, Ui.MUTED));
        info.setPadding(0, dp(1), 0, 0);
        col.addView(info);
        card.addView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        r.view = card;
        return r;
    }

    /** Shows whether a line holds the piece that is on, and whether it is mixing or heard. */
    private void mark(Row r, Library.Station g, boolean current, boolean playing, boolean mixing) {
        r.title.setTextColor(current ? Logos.color(g).light : Ui.TEXT);
        boolean spin = current && mixing;
        r.spinner.setVisibility(spin ? VISIBLE : GONE);
        r.eq.setVisibility(!spin && playing ? VISIBLE : GONE);
        r.eq.setDancing(!spin && playing);
        r.mark.setVisibility(!spin && !playing ? VISIBLE : GONE);
    }

    // ------------------------------------------------------------------------------------------ what a search finds
    private Hit hit() {
        Hit h = new Hit();
        hits.add(h);
        return h;
    }

    /** Fills the results for the words and shows them in place of the groups; without words the groups come back. */
    private void find() {
        hits.clear();
        boolean searching = !words.trim().isEmpty();
        browse.setVisibility(searching ? GONE : VISIBLE);
        results.setVisibility(searching ? VISIBLE : GONE);
        if (!searching) return;
        if (index == null) index = new ScoreSearch(scores);
        ScoreSearch.Found found = index.find(words);
        if (found.subs.isEmpty() && found.pieces.isEmpty()) {
            hit().hint = activity.getString(R.string.search_nothing, words.trim());
            return;
        }
        if (!found.subs.isEmpty()) {
            hit().heading = activity.getString(R.string.score_found_subs);
            for (ScoreSearch.Sub s : found.subs.subList(0, Math.min(SUB_HITS, found.subs.size()))) hit().sub = s;
        }
        if (!found.pieces.isEmpty()) {
            hit().heading = activity.getString(R.string.score_found_pieces);
            for (ScoreSearch.Piece p : found.pieces) hit().piece = p;
        }
    }

    private View hitView(Hit h) {
        if (h.heading != null) {
            TextView t = Ui.strong(activity, h.heading, 14, Ui.SUN);
            t.setPadding(dp(20), dp(12), dp(20), dp(4));
            return t;
        }
        if (h.hint != null) {
            TextView t = Ui.text(activity, h.hint, 15, Ui.MUTED);
            t.setGravity(Gravity.CENTER);
            t.setPadding(dp(32), dp(40), dp(32), dp(16));
            return t;
        }
        final Library.Station g = h.sub != null ? h.sub.group : h.piece.group;
        final Row r;
        if (h.sub != null) {
            final ScoreSearch.Sub s = h.sub;
            r = made(g, s.name, Ui.nameOf(activity, g) + " • " + summary(g, s.from, s.to), s.from, s.to, R.drawable.ic_score);
            r.view.setOnClickListener(v -> {
                search.keyboardAway();
                actions.show(g.name, s.name);
            });
        } else {
            final int piece = h.piece.index;
            Schedule.Track t = h.piece.track();
            r = made(g, t.title, Ui.fmt(t.sec) + " • " + t.artist + " • " + Ui.nameOf(activity, g), piece, piece + 1,
                    R.drawable.ic_play);
            r.view.setOnClickListener(v -> {
                search.keyboardAway();
                actions.play(g.name, piece);
            });
        }
        boolean current = g.name.equals(onGroup) && onPiece >= r.from && onPiece < r.to;
        mark(r, g, current, current && onPlaying, current && onMixing);
        FrameLayout frame = new FrameLayout(activity);
        frame.setPadding(dp(14), dp(3), dp(14), dp(3));
        frame.addView(r.view);
        return frame;
    }

    private final class Hits extends BaseAdapter {
        @Override
        public int getCount() {
            return hits.size();
        }

        @Override
        public Object getItem(int i) {
            return hits.get(i);
        }

        @Override
        public long getItemId(int i) {
            return i;
        }

        @Override
        public boolean isEnabled(int i) {
            return false;                                 // the lines handle their taps themselves
        }

        @Override
        public boolean areAllItemsEnabled() {
            return false;
        }

        @Override
        public int getItemViewType(int i) {
            return IGNORE_ITEM_VIEW_TYPE;                 // every line is made anew
        }

        @Override
        public View getView(int i, View old, ViewGroup parent) {
            View v = hitView(hits.get(i));
            v.setLayoutParams(new AbsListView.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
            return v;
        }
    }

    /** Marks what is playing; `radio` may be null. */
    void update(RadioService radio) {
        boolean on = radio != null && radio.state != RadioService.STOPPED && radio.isScore();
        String group = on ? radio.stationName : "";
        int piece = on ? radio.episodeIndex() : -1;
        boolean mixing = on && radio.mixTotal() > 0;
        boolean sounding = on && radio.state == RadioService.PLAYING;
        String title = on ? radio.title : "";
        boolean changed = !group.equals(onGroup) || piece != onPiece || sounding != onPlaying
                || mixing != onMixing || !title.equals(onTitle);
        if (changed) {
            onGroup = group;
            onPiece = piece;
            onPlaying = sounding;
            onMixing = mixing;
            onTitle = title;
            if (!hits.isEmpty()) adapter.notifyDataSetChanged();
        } else if (rowsUpdated) {
            return;
        }
        rowsUpdated = true;
        if (open == null) {
            for (int i = 0; i < states.size() && i < scores.size(); i++) {
                boolean this_ = on && radio.stationName.equals(scores.get(i).name);
                String text = this_ ? (mixing ? activity.getString(R.string.mixing_stems, radio.mixDone(), radio.mixTotal())
                        : activity.getString(R.string.score_playing, radio.title)) : "";
                if (!text.contentEquals(states.get(i).getText())) states.get(i).setText(text);
                states.get(i).setVisibility(this_ ? VISIBLE : GONE);
                if (i < cardSpinners.size()) cardSpinners.get(i).setVisibility(this_ && mixing ? VISIBLE : GONE);
            }
            return;
        }
        for (Row r : rows) {
            int at = on && radio.stationName.equals(open.name) ? radio.episodeIndex() : -1;
            boolean current = at >= r.from && at < r.to;
            boolean playing = current && radio.state == RadioService.PLAYING;
            mark(r, open, current, playing, current && mixing);
        }
    }
}
