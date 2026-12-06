package org.awctool.radio;

import android.Manifest;
import android.app.Activity;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.ServiceConnection;
import android.content.pm.PackageManager;
import android.content.res.Configuration;
import android.content.res.ColorStateList;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.graphics.drawable.GradientDrawable;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.AbsListView;
import android.widget.BaseAdapter;
import android.widget.FrameLayout;
import android.widget.GridView;
import android.widget.ImageButton;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import java.util.ArrayList;
import java.util.List;

/**
 * The five tabs of the app (the stations, the songs on demand, the podcasts, the score and the alarms), the small player
 * at the bottom and the large ones over the whole screen. All the playing is done by RadioService.
 */
public class MainActivity extends Activity implements PackStore.Listener {
    static final String ACTION_SHOW_ALARMS = "org.awctool.radio.SHOW_ALARMS";
    private static final int REQ_PICK = 42;
    private static final int[] SLEEP_MINUTES = {0, 15, 30, 45, 60, 90};
    private static final int TAB_RADIO = 0, TAB_ALARMS = 1, TAB_PODCASTS = 2, TAB_SCORE = 3, TAB_MUSIC = 4;

    private final Handler handler = new Handler(Looper.getMainLooper());
    private List<Library.Station> stations, podcasts, scores;
    private RadioService service;
    private boolean bound;
    private int tab = TAB_RADIO;
    private boolean playerOpen;

    private FrameLayout root;
    private GridView grid;
    private StationAdapter adapter;
    private AlarmList alarms;
    private PlayerScreen player;
    private EpisodeScreen episodePlayer;
    private View overlay;                                  // the large player that is shown: one of the two above
    private PodcastList podcastList;
    private String podcastShown;                           // podcasts tab: whose episodes are listed, or null
    private ScoreList scoreList;
    private String scoreShown, scoreSub;                   // score tab: the group and sub group that are listed, or null
    private String scoreWords = "";                        // ... and what is searched in the score
    private MusicList musicList;
    private String musicShown, musicWords = "";             // on demand: what is listed (null: the start), what is searched
    private Music music;
    private TextView headline, alarmHint;
    private LinearLayout alarmChip;

    private LinearLayout mini;
    private ImageView miniLogo;
    private TextView miniTitle, miniSub;
    private ImageButton miniToggle, miniNext;
    private boolean miniPodcast;
    private Boolean miniPlaying;
    private Heard heardCache;
    private boolean justCreated;
    private ProgressBar miniBar, miniSpinner;
    private View miniSpinnerBg;
    private Object miniShown;
    private int scrolledTo = -1, ticks;

    private final ServiceConnection conn = new ServiceConnection() {
        @Override
        public void onServiceConnected(ComponentName name, IBinder binder) {
            service = ((RadioService.LocalBinder) binder).get();
        }

        @Override
        public void onServiceDisconnected(ComponentName name) {
            service = null;
        }
    };

    private final Runnable refresh = new Runnable() {
        @Override
        public void run() {
            try {
                update();
            } catch (RuntimeException e) {
                AppLog.e("update", e);
            }
            handler.postDelayed(this, 250);
        }
    };

    private int dp(float v) {
        return Ui.dp(this, v);
    }

    // ------------------------------------------------------------------------------------------ screens
    @Override
    protected void onCreate(Bundle state) {
        super.onCreate(state);
        if (state != null) {
            tab = state.getInt("tab", TAB_RADIO);
            playerOpen = state.getBoolean("player", false);
            podcastShown = state.getString("podcast");
            scoreShown = state.getString("scoreGroup");
            scoreSub = state.getString("scoreSub");
            scoreWords = state.getString("scoreWords", "");
            musicShown = state.getString("music");
            musicWords = state.getString("musicWords", "");
        }
        if (ACTION_SHOW_ALARMS.equals(getIntent().getAction())) tab = TAB_ALARMS;
        justCreated = true;
        buildScreen();
        askForNotifications();
    }

    @Override
    protected void onSaveInstanceState(Bundle out) {
        super.onSaveInstanceState(out);
        out.putInt("tab", tab);
        out.putBoolean("player", playerOpen);
        out.putString("podcast", podcastShown);
        out.putString("scoreGroup", scoreShown);
        out.putString("scoreSub", scoreSub);
        out.putString("scoreWords", scoreWords);
        out.putString("music", musicShown);
        out.putString("musicWords", musicWords);
    }

    private void askForNotifications() {
        if (anyPack() || !Alarms.list(this).isEmpty()) AlarmList.askForNotifications(this);
    }

    private boolean anyPack() {
        return !stations.isEmpty() || !podcasts.isEmpty() || !scores.isEmpty() || !music.songs.isEmpty();
    }

    /** The whole screen for the current station list; called again when packs come or go. */
    private void buildScreen() {
        grid = null;
        adapter = null;
        alarms = null;
        mini = null;
        miniShown = null;
        player = null;
        episodePlayer = null;
        overlay = null;
        podcastList = null;
        scoreList = null;
        musicList = null;
        miniPodcast = false;
        alarmChip = null;
        scrolledTo = -1;
        stations = PackStore.get(this).stations;
        podcasts = PackStore.get(this).podcasts;
        scores = PackStore.get(this).scores;
        music = PackStore.get(this).music();

        root = new FrameLayout(this);
        root.setBackgroundColor(Ui.NIGHT);
        LinearLayout main = new LinearLayout(this);
        main.setOrientation(LinearLayout.VERTICAL);
        root.addView(main);
        boolean low = getResources().getConfiguration().screenHeightDp < 480;           // a phone held sideways

        // header: the name in the lettering of the icon; under it the next alarm, if one is set
        LinearLayout head = new LinearLayout(this);
        head.setGravity(Gravity.CENTER_VERTICAL);
        head.setPadding(dp(20), dp(low ? 4 : 14), dp(8), dp(low ? 2 : 8));
        LinearLayout titles = new LinearLayout(this);
        titles.setOrientation(low ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
        titles.setGravity(Gravity.CENTER_VERTICAL | Gravity.START);
        headline = Ui.display(this, getString(tab == TAB_ALARMS ? R.string.tab_alarms : tab == TAB_PODCASTS ? R.string.tab_podcasts
                : tab == TAB_SCORE ? R.string.tab_score : tab == TAB_MUSIC ? R.string.tab_music : R.string.app_name), low ? 26 : 34,
                Ui.TEXT);
        headline.setIncludeFontPadding(true);
        titles.addView(headline);
        if (tab == TAB_RADIO) {
            alarmChip = new LinearLayout(this);
            alarmChip.setGravity(Gravity.CENTER_VERTICAL);
            alarmChip.setPadding(0, dp(4), dp(12), dp(4));
            if (low) alarmChip.setPadding(dp(20), dp(4), dp(12), dp(4));
            ImageView bell = new ImageView(this);
            bell.setImageResource(R.drawable.ic_alarm);
            bell.setColorFilter(Ui.SUN);
            alarmChip.addView(bell, new LinearLayout.LayoutParams(dp(16), dp(16)));
            alarmHint = Ui.text(this, "", 13, Ui.MUTED);
            alarmHint.setPadding(dp(6), 0, 0, 0);
            alarmChip.addView(alarmHint);
            alarmChip.setBackground(Ui.ripple(null, new ColorDrawable(Color.WHITE)));
            alarmChip.setClickable(true);
            alarmChip.setFocusable(true);
            alarmChip.setOnClickListener(v -> showTab(TAB_ALARMS));
            alarmChip.setVisibility(View.GONE);
            titles.addView(alarmChip);
        }
        head.addView(titles, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        ImageButton menu = Ui.icon(this, R.drawable.ic_more, getString(R.string.act_menu), 48, Ui.TEXT);
        menu.setOnClickListener(v -> showMenu());
        head.addView(menu, new LinearLayout.LayoutParams(dp(48), dp(48)));
        main.addView(head);

        LinearLayout.LayoutParams fill = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f);
        if (tab == TAB_ALARMS) {
            alarms = new AlarmList(this);
            main.addView(alarms, fill);
        } else if (tab == TAB_MUSIC && anyPack()) {
            musicList = new MusicList(this, music, musicShown, musicWords, new MusicList.Actions() {
                @Override
                public void show(String view) {
                    musicShown = view;
                    musicWords = "";
                    buildScreen();
                }

                @Override
                public void searched(String words) {
                    musicWords = words;
                }

                @Override
                public void play(String queue, int index) {
                    playEpisode(queue, index);
                }
            });
            main.addView(musicList, fill);
        } else if (tab == TAB_SCORE && anyPack()) {
            int at = Catalog.indexOf(scores, scoreShown);
            if (at < 0) scoreShown = scoreSub = null;
            scoreList = new ScoreList(this, scores, at < 0 ? null : scores.get(at), scoreSub, scoreWords, new ScoreList.Actions() {
                @Override
                public void show(String group, String sub) {
                    showScore(group, sub);
                }

                @Override
                public void searched(String words) {
                    scoreWords = words;
                }

                @Override
                public void play(String group, int piece) {
                    playEpisode(group, piece);
                }
            });
            main.addView(scoreList, fill);
        } else if (tab == TAB_PODCASTS && anyPack()) {
            int at = Catalog.indexOf(podcasts, podcastShown);
            if (at < 0) podcastShown = null;
            podcastList = new PodcastList(this, podcasts, at < 0 ? null : podcasts.get(at), new PodcastList.Actions() {
                @Override
                public void show(String podcast) {
                    showPodcast(podcast);
                }

                @Override
                public void play(String podcast, int episode) {
                    playEpisode(podcast, episode);
                }
            });
            main.addView(podcastList, fill);
        } else if (stations.isEmpty()) {
            main.addView(buildSetup(), fill);
        } else {
            grid = new GridView(this);
            grid.setNumColumns(columns());
            grid.setStretchMode(GridView.STRETCH_COLUMN_WIDTH);
            grid.setHorizontalSpacing(dp(8));
            grid.setVerticalSpacing(dp(10));
            grid.setPadding(dp(12), dp(2), dp(12), dp(12));
            grid.setClipToPadding(false);
            grid.setSelector(new ColorDrawable(Color.TRANSPARENT));
            grid.setVerticalScrollBarEnabled(false);
            grid.setVerticalFadingEdgeEnabled(true);
            grid.setFadingEdgeLength(dp(18));
            adapter = new StationAdapter();
            grid.setAdapter(adapter);
            grid.setOnItemClickListener((p, v, pos, id) -> play(pos));
            main.addView(grid, fill);
        }
        if (anyPack()) main.addView(buildMini());
        main.addView(buildTabs(low));

        if (!stations.isEmpty()) {
            player = new PlayerScreen(this, low, new PlayerScreen.Actions() {
                @Override
                public void close() {
                    openPlayer(false);
                }

                @Override
                public void toggle() {
                    MainActivity.this.toggle();
                }

                @Override
                public void skip(int delta) {
                    MainActivity.this.skip(delta);
                }

                @Override
                public void sleep() {
                    showSleepSheet();
                }

                @Override
                public void content() {
                    showContent();
                }

                @Override
                public void alarm() {
                    Library.Station st = shownStation();
                    AlarmEditActivity.open(MainActivity.this, 0, st == null ? null : st.name);
                }
            });
            player.setVisibility(View.GONE);
            root.addView(player);
        }
        if (!podcasts.isEmpty() || !scores.isEmpty() || !music.songs.isEmpty()) {
            episodePlayer = new EpisodeScreen(this, low, new EpisodeScreen.Actions() {
                @Override
                public void close() {
                    openPlayer(false);
                }

                @Override
                public void toggle() {
                    MainActivity.this.toggle();
                }

                @Override
                public void jump(int seconds) {
                    MainActivity.this.jump(seconds);
                }

                @Override
                public void seek(double seconds) {
                    if (service == null || !service.isPodcast()) return;
                    startService(new Intent(MainActivity.this, RadioService.class).setAction(RadioService.ACTION_SEEK)
                            .putExtra(RadioService.EXTRA_SECONDS, seconds));
                }

                @Override
                public void skip(int delta) {
                    command(delta < 0 ? RadioService.ACTION_PREV : RadioService.ACTION_NEXT);
                }

                @Override
                public void sleep() {
                    showSleepSheet();
                }

                @Override
                public void shuffle() {
                    command(RadioService.ACTION_SHUFFLE);
                }

                @Override
                public void repeat() {
                    command(RadioService.ACTION_REPEAT);
                }

                @Override
                public void episodes(String name) {
                    openPlayer(false);
                    if (name.startsWith(Music.PREFIX)) {
                        tab = TAB_MUSIC;
                        String list = Music.listOf(name);
                        musicShown = list.equals(Music.ALL) ? MusicList.SONGS : list.startsWith(Music.SEARCH) ? null : list;
                        musicWords = list.startsWith(Music.SEARCH) ? list.substring(Music.SEARCH.length()) : "";
                    } else if (Catalog.indexOf(scores, name) >= 0) {
                        tab = TAB_SCORE;
                        scoreShown = name;
                        scoreSub = service != null && name.equals(service.stationName) ? service.artist : null;
                        scoreWords = "";
                    } else {
                        tab = TAB_PODCASTS;
                        podcastShown = name;
                    }
                    buildScreen();
                }
            });
            episodePlayer.setVisibility(View.GONE);
            root.addView(episodePlayer);
        }
        overlay = playerOpen ? wantedPlayer() : null;
        if (overlay != null) overlay.setVisibility(View.VISIBLE);
        else playerOpen = false;
        Ui.applySystemInsets(root);
        setContentView(root);
        update();
        getWindow().setStatusBarColor(playerOpen ? colorOf(overlay) : Ui.NIGHT);
        getWindow().setNavigationBarColor(playerOpen ? Ui.NIGHT : Ui.SURFACE);
    }

    /** The podcast, score group or queue of songs that is on (playing or paused), or null. */
    private Library.Station demandOn() {
        if (service == null || service.state == RadioService.STOPPED || !service.isPodcast()) return null;
        if (service.isMusic()) return PackStore.get(this).onDemand(service.stationName);
        int i = Catalog.indexOf(podcasts, service.stationName);
        if (i >= 0) return podcasts.get(i);
        i = Catalog.indexOf(scores, service.stationName);
        return i < 0 ? null : scores.get(i);
    }

    /** The large player for what is on: the one of the podcasts, else the radio's; null if there is none. */
    private View wantedPlayer() {
        return demandOn() != null && episodePlayer != null ? episodePlayer : podcastArea() || scoreArea() || musicArea() ? null
                : player;
    }

    private int colorOf(View v) {
        return v == episodePlayer && episodePlayer != null ? episodePlayer.color() : player != null ? player.color() : Ui.NIGHT;
    }

    private void showPodcast(String name) {
        podcastShown = name;
        buildScreen();
    }

    private void showScore(String group, String sub) {
        scoreShown = group;
        scoreSub = group == null ? null : sub;
        scoreWords = "";
        buildScreen();
    }

    private void showTab(int which) {
        if (tab == which) return;
        tab = which;
        buildScreen();
    }

    private View buildTabs(boolean low) {
        LinearLayout bar = new LinearLayout(this);
        bar.setBackgroundColor(Ui.SURFACE);
        bar.addView(tabButton(TAB_RADIO, R.drawable.ic_radio, R.string.tab_radio, low), new LinearLayout.LayoutParams(0, dp(low ? 48 : 68), 1f));
        bar.addView(tabButton(TAB_MUSIC, R.drawable.ic_music, R.string.tab_music, low), new LinearLayout.LayoutParams(0, dp(low ? 48 : 68), 1f));
        bar.addView(tabButton(TAB_PODCASTS, R.drawable.ic_podcast, R.string.tab_podcasts, low), new LinearLayout.LayoutParams(0, dp(low ? 48 : 68), 1f));
        bar.addView(tabButton(TAB_SCORE, R.drawable.ic_score, R.string.tab_score, low), new LinearLayout.LayoutParams(0, dp(low ? 48 : 68), 1f));
        bar.addView(tabButton(TAB_ALARMS, R.drawable.ic_alarm, R.string.tab_alarms, low), new LinearLayout.LayoutParams(0, dp(low ? 48 : 68), 1f));
        return bar;
    }

    private View tabButton(final int which, int icon, int label, boolean low) {
        boolean on = tab == which;
        LinearLayout t = new LinearLayout(this);
        t.setOrientation(low ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
        t.setGravity(Gravity.CENTER);
        ImageView i = new ImageView(this);
        i.setImageResource(icon);
        i.setColorFilter(on ? Ui.SUN : Ui.MUTED);
        i.setPadding(dp(16), dp(4), dp(16), dp(4));
        if (on) i.setBackground(Ui.rounded(this, Ui.RAISED, 16));
        t.addView(i, new LinearLayout.LayoutParams(dp(56), dp(32)));
        boolean narrow = getResources().getConfiguration().screenWidthDp < 380;      // five names side by side
        TextView n = Ui.oneLine(Ui.strong(this, getString(label), narrow ? 11 : 12, on ? Ui.TEXT : Ui.MUTED));
        n.setPadding(low ? dp(6) : 0, low ? 0 : dp(3), 0, 0);
        t.addView(n, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        t.setBackground(Ui.ripple(null, new ColorDrawable(Color.WHITE)));
        t.setClickable(true);
        t.setFocusable(true);
        t.setSelected(on);
        t.setContentDescription(getString(label));
        t.setOnClickListener(v -> showTab(which));
        return t;
    }

    /** The podcast one can go on with (the one played last), or null. */
    private Library.Station resumable() {
        if (podcasts == null || podcasts.isEmpty()) return null;
        int i = Catalog.indexOf(podcasts, new Heard(this).lastShow());
        return i < 0 ? null : podcasts.get(i);
    }

    /** Nothing is playing and the podcasts are open: the small player belongs to them, not to the radio. */
    private boolean podcastArea() {
        return tab == TAB_PODCASTS && (service == null || service.state == RadioService.STOPPED);
    }

    /** Nothing is playing and the songs on demand are open: there is nothing a small player could go on with. */
    private boolean musicArea() {
        return tab == TAB_MUSIC && (service == null || service.state == RadioService.STOPPED);
    }

    /** Nothing is playing and the score is open: there is nothing a small player could go on with. */
    private boolean scoreArea() {
        return tab == TAB_SCORE && (service == null || service.state == RadioService.STOPPED);
    }

    /** The small player: what is on (or what was on last), play/pause, next; a tap opens the large one. */
    private View buildMini() {
        mini = new LinearLayout(this);
        mini.setOrientation(LinearLayout.VERTICAL);
        Ui.clip(mini, 20);
        mini.setClickable(true);
        mini.setFocusable(true);
        mini.setOnClickListener(v -> {
            Library.Station p = podcastArea() ? resumable() : null;
            if (p != null) showPodcast(p.name);
            else openPlayer(true);
        });
        miniPlaying = null;
        miniShown = null;
        miniPodcast = false;
        LinearLayout line = new LinearLayout(this);
        line.setGravity(Gravity.CENTER_VERTICAL);
        line.setPadding(dp(10), dp(9), dp(4), dp(7));
        FrameLayout logoWrap = new FrameLayout(this);
        miniLogo = new Ui.SquareImage(this, 12);
        logoWrap.addView(miniLogo, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
        miniSpinnerBg = new View(this);
        miniSpinnerBg.setBackground(Ui.rounded(this, 0x88000000, 12));
        miniSpinnerBg.setVisibility(View.GONE);
        logoWrap.addView(miniSpinnerBg, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
        miniSpinner = new ProgressBar(this);
        miniSpinner.setIndeterminate(true);
        miniSpinner.setIndeterminateTintList(ColorStateList.valueOf(Color.WHITE));
        miniSpinner.setVisibility(View.GONE);
        logoWrap.addView(miniSpinner, new FrameLayout.LayoutParams(dp(26), dp(26), Gravity.CENTER));
        line.addView(logoWrap, new LinearLayout.LayoutParams(dp(48), dp(48)));
        LinearLayout col = new LinearLayout(this);
        col.setOrientation(LinearLayout.VERTICAL);
        col.setPadding(dp(12), 0, dp(4), 0);
        miniTitle = Ui.oneLine(Ui.strong(this, "", 15, Color.WHITE));
        miniSub = Ui.oneLine(Ui.text(this, "", 12, 0xCCFFFFFF));
        col.addView(miniTitle);
        col.addView(miniSub);
        line.addView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        miniToggle = Ui.icon(this, R.drawable.ic_play, getString(R.string.act_play), 48, Color.WHITE);
        miniToggle.setOnClickListener(v -> toggle());
        line.addView(miniToggle, new LinearLayout.LayoutParams(dp(48), dp(48)));
        miniNext = Ui.icon(this, R.drawable.ic_next, getString(R.string.act_next), 48, Color.WHITE);
        miniNext.setOnClickListener(v -> {
            Library.Station on = demandOn();
            if (on != null && on.score == null && !on.music) jump(RadioService.FORWARD_SECONDS);
            else skip(1);
        });
        line.addView(miniNext, new LinearLayout.LayoutParams(dp(48), dp(48)));
        mini.addView(line);
        miniBar = new ProgressBar(this, null, android.R.attr.progressBarStyleHorizontal);
        miniBar.setMax(1000);
        miniBar.setProgressDrawable(Ui.progressLine(this, 0x33FFFFFF, Color.WHITE));
        LinearLayout.LayoutParams bp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(3));
        bp.setMargins(dp(14), 0, dp(14), dp(1));
        mini.addView(miniBar, bp);
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        lp.setMargins(dp(10), dp(4), dp(10), dp(8));
        mini.setLayoutParams(lp);
        return mini;
    }

    private void openPlayer(boolean open) {
        if (open == playerOpen || (open && wantedPlayer() == null)) return;
        playerOpen = open;
        if (open) {
            overlay = wantedPlayer();
            final View v = overlay;
            v.animate().cancel();
            v.setVisibility(View.VISIBLE);
            v.setTranslationY(root.getHeight());
            v.animate().translationY(0).setDuration(240).setInterpolator(new android.view.animation.DecelerateInterpolator()).start();
            update();
            getWindow().setStatusBarColor(colorOf(v));
            getWindow().setNavigationBarColor(Ui.NIGHT);
        } else {
            final View v = overlay;
            if (v != null) {
                v.animate().cancel();
                v.animate().translationY(root.getHeight()).setDuration(200).withEndAction(() -> {
                    if (!playerOpen || overlay != v) v.setVisibility(View.GONE);
                }).start();
            }
            getWindow().setStatusBarColor(Ui.NIGHT);
            getWindow().setNavigationBarColor(Ui.SURFACE);
        }
    }

    /** What is on changed from radio to podcast or back (e.g. from the car) while the large player is open. */
    private void switchPlayer() {
        View want = wantedPlayer();
        if (want == overlay) return;
        boolean over = overlay != null && overlay == episodePlayer && (service == null || service.state == RadioService.STOPPED);
        if (want == null || over) {                          // the podcast is over: nothing to switch to
            openPlayer(false);
            return;
        }
        if (overlay != null) {
            overlay.animate().cancel();
            overlay.setVisibility(View.GONE);
        }
        overlay = want;
        want.animate().cancel();
        want.setTranslationY(0);
        want.setVisibility(View.VISIBLE);
        getWindow().setStatusBarColor(colorOf(want));
    }

    @Override
    public void onBackPressed() {
        if (playerOpen) openPlayer(false);
        else if (tab == TAB_PODCASTS && podcastShown != null) showPodcast(null);
        else if (tab == TAB_SCORE && !scoreWords.isEmpty()) showScore(scoreShown, scoreSub);   // back to what it covered
        else if (tab == TAB_SCORE && scoreShown != null) showScore(scoreSub == null ? null : scoreShown, null);
        else if (tab == TAB_MUSIC && (musicShown != null || !musicWords.isEmpty())) {
            // from a search back to what it covered; from an artist to the artists; else to the start
            musicShown = !musicWords.isEmpty() ? musicShown
                    : musicShown.startsWith(Music.ARTIST) ? MusicList.ARTISTS : null;
            musicWords = "";
            buildScreen();
        }
        else if (tab != TAB_RADIO) showTab(TAB_RADIO);
        else super.onBackPressed();
    }

    @Override
    public void onStationsChanged() {
        int top = grid != null ? grid.getFirstVisiblePosition() : 0;
        buildScreen();
        if (grid != null) grid.setSelection(top);
        askForNotifications();
        handleVoice(getIntent());
    }

    private int columns() {
        int w = getResources().getConfiguration().screenWidthDp;
        return Math.max(3, Math.min(8, w / 118));
    }

    @Override
    public void onConfigurationChanged(Configuration cfg) {
        super.onConfigurationChanged(cfg);
        int top = grid != null ? grid.getFirstVisiblePosition() : 0;
        buildScreen();
        if (grid != null) grid.setSelection(top);
    }

    /** No station yet (first start, or an empty folder): the icon, what to do and the button. */
    private View buildSetup() {
        LinearLayout setup = new LinearLayout(this);
        setup.setOrientation(LinearLayout.VERTICAL);
        setup.setGravity(Gravity.CENTER);
        setup.setPadding(dp(32), dp(16), dp(32), dp(32));
        ImageView ico = new ImageView(this);
        ico.setImageResource(R.drawable.logo);
        Ui.clip(ico, 30);
        ico.setElevation(dp(10));
        setup.addView(ico, new LinearLayout.LayoutParams(dp(128), dp(128)));
        boolean chosen = PackStore.folder(this) != null;
        TextView head = Ui.display(this, getString(chosen ? R.string.folder_empty_title : R.string.setup_title), 30, Ui.TEXT);
        head.setIncludeFontPadding(true);
        head.setGravity(Gravity.CENTER);
        head.setPadding(0, dp(20), 0, dp(8));
        setup.addView(head);
        TextView msg = Ui.text(this, chosen ? getString(R.string.folder_empty, PackStore.folderName(this)) : getString(R.string.setup_hint), 15, Ui.MUTED);
        msg.setGravity(Gravity.CENTER);
        msg.setLineSpacing(0, 1.15f);
        msg.setPadding(0, 0, 0, dp(24));
        setup.addView(msg);
        List<String> wrong = new ArrayList<>(PackStore.get(this).problems);
        if (!PackStore.error.isEmpty()) wrong.add(0, getString(R.string.folder_error, PackStore.error));
        if (!wrong.isEmpty()) {
            TextView err = Ui.text(this, android.text.TextUtils.join("\n", wrong.subList(0, Math.min(5, wrong.size()))), 13, Ui.WARN);
            err.setGravity(Gravity.CENTER);
            err.setPadding(0, 0, 0, dp(16));
            setup.addView(err);
        }
        TextView pick = Ui.button(this, getString(R.string.choose_folder), !chosen);
        pick.setOnClickListener(v -> pickFolder());
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        if (chosen) {
            TextView again = Ui.button(this, getString(R.string.menu_reload), true);
            again.setOnClickListener(v -> reload());
            setup.addView(again, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT));
            lp.topMargin = dp(12);
        }
        setup.addView(pick, lp);
        ScrollView sv = new ScrollView(this);
        sv.setFillViewport(true);
        sv.addView(setup);
        return sv;
    }

    // ------------------------------------------------------------------------------------------ lifecycle
    /** "Hey Google, play <station> on AWC Radio" starts the app with this intent (the query is empty for "play something"). */
    private void handleVoice(Intent in) {
        if (in == null || !"android.media.action.MEDIA_PLAY_FROM_SEARCH".equals(in.getAction())) return;
        in.setAction(Intent.ACTION_MAIN);                                  // handle it once
        if (stations == null || stations.isEmpty()) return;
        String q = in.getStringExtra(android.app.SearchManager.QUERY);
        Intent i = new Intent(this, RadioService.class).setAction(RadioService.ACTION_PLAY).putExtra(RadioService.EXTRA_QUERY, q == null ? "" : q);
        if (Build.VERSION.SDK_INT >= 26) startForegroundService(i);
        else startService(i);
    }

    @Override
    protected void onNewIntent(Intent in) {
        super.onNewIntent(in);
        setIntent(in);
        if (ACTION_SHOW_ALARMS.equals(in.getAction())) {
            playerOpen = false;
            tab = TAB_ALARMS;
            buildScreen();
        }
        handleVoice(in);
    }

    @Override
    protected void onStart() {
        super.onStart();
        bound = bindService(new Intent(this, RadioService.class), conn, Context.BIND_AUTO_CREATE);
        PackStore.addListener(this);
        Installer.attach(this);
        Updates.onStart(this);
        Catalog now = PackStore.get(this);
        if (stations != now.stations || podcasts != now.podcasts || scores != now.scores) buildScreen();   // changed while away
        else if (alarms != null) alarms.refresh();                         // back from the editor or the settings
        if (justCreated) {
            justCreated = false;
        } else {
            PackStore.refresh(this, null);                                 // new files in the folder?
        }
        ticks = 0;                                                         // force immediate alarmChip refresh on start
        handler.post(refresh);
        handleVoice(getIntent());
        // an alarm that is ringing comes first (also when Android could not show its screen by itself)
        if (AlarmService.running != null) startActivity(new Intent(this, AlarmActivity.class));
    }

    @Override
    protected void onStop() {
        handler.removeCallbacks(refresh);
        PackStore.removeListener(this);
        Installer.detach(this);
        if (bound) {
            try {
                unbindService(conn);
            } catch (IllegalArgumentException ignored) {
            }
            bound = false;
        }
        service = null;
        super.onStop();
    }

    @Override
    public void onRequestPermissionsResult(int request, String[] permissions, int[] results) {
        super.onRequestPermissionsResult(request, permissions, results);
        if (alarms != null) alarms.refresh();
    }

    // ------------------------------------------------------------------------------------------ commands
    private void playEpisode(String podcast, int episode) {
        Intent i = new Intent(this, RadioService.class).setAction(RadioService.ACTION_EPISODE)
                .putExtra(RadioService.EXTRA_STATION, podcast).putExtra(RadioService.EXTRA_EPISODE, episode);
        if (Build.VERSION.SDK_INT >= 26) startForegroundService(i);
        else startService(i);
    }

    private void jump(int seconds) {
        if (service == null || !service.isPodcast()) return;
        startService(new Intent(this, RadioService.class).setAction(RadioService.ACTION_JUMP)
                .putExtra(RadioService.EXTRA_SECONDS, seconds));
    }

    private void play(int index) {
        if (index < 0 || index >= stations.size()) return;
        Intent i = new Intent(this, RadioService.class).setAction(RadioService.ACTION_PLAY)
                .putExtra(RadioService.EXTRA_STATION, stations.get(index).name);
        if (Build.VERSION.SDK_INT >= 26) startForegroundService(i);
        else startService(i);
    }

    private void command(String action) {
        if (service == null || service.state == RadioService.STOPPED) return;
        startService(new Intent(this, RadioService.class).setAction(action));
    }

    private void toggle() {
        if (service != null && service.state != RadioService.STOPPED) {
            command(RadioService.ACTION_TOGGLE);
        } else if (tab == TAB_SCORE || tab == TAB_MUSIC) {
            return;                                                                    // a piece or song is chosen in the list
        } else if (tab == TAB_PODCASTS) {                                              // go on with the podcast
            Library.Station p = resumable();
            if (p != null) playEpisode(p.name, Math.max(0, new Heard(this).resumeAt(p)));
        } else if (stations != null && !stations.isEmpty()) {
            play(Math.max(0, lastIndex()));                                            // continue with the last station
        }
    }

    /** Previous or next station; with a stopped radio it starts the neighbour of the last one. */
    private void skip(int delta) {
        if (service != null && service.state != RadioService.STOPPED) {
            command(delta < 0 ? RadioService.ACTION_PREV : RadioService.ACTION_NEXT);
        } else if (stations != null && !stations.isEmpty()) {
            int n = stations.size();
            play(((Math.max(0, lastIndex()) + delta) % n + n) % n);
        }
    }

    private int lastIndex() {
        return Catalog.indexOf(stations, getSharedPreferences(RadioService.PREFS, MODE_PRIVATE).getString(RadioService.PREF_LAST, ""));
    }

    /** The station on air, else the one that "play" would start. */
    private Library.Station shownStation() {
        if (stations == null || stations.isEmpty()) return null;
        int i = service != null && service.state != RadioService.STOPPED ? Catalog.indexOf(stations, service.stationName) : -1;
        if (i < 0) i = Math.max(0, lastIndex());
        return stations.get(i);
    }

    private void setSleep(int minutes) {
        if (service == null || service.state == RadioService.STOPPED) {
            Toast.makeText(this, R.string.sleep_needs_play, Toast.LENGTH_SHORT).show();
            return;
        }
        startService(new Intent(this, RadioService.class).setAction(RadioService.ACTION_SLEEP).putExtra(RadioService.EXTRA_MINUTES, minutes));
        Toast.makeText(this, minutes > 0 ? getString(R.string.sleep_set, minutes) : getString(R.string.sleep_cleared), Toast.LENGTH_SHORT).show();
    }

    /** The switches for what comes between the songs; a playing station goes on with its other programme. */
    private void showContent() {
        Library.Station st = shownStation();
        if (st != null && st.hasMore()) Content.sheet(this, st);
    }

    // ------------------------------------------------------------------------------------------ menu and dialogs
    private void showMenu() {
        List<Ui.Choice> m = new ArrayList<>();
        m.add(new Ui.Choice(getString(R.string.menu_sleep), null, false, this::showSleepSheet));
        m.add(new Ui.Choice(getString(R.string.settings), null, false, () -> startActivity(new Intent(this, SettingsActivity.class))));
        Ui.sheet(this, getString(R.string.app_name), m);
    }

    private void showSleepSheet() {
        List<Ui.Choice> out = new ArrayList<>();
        boolean off = service == null || service.sleepAt <= System.currentTimeMillis();
        for (int min : SLEEP_MINUTES) {
            out.add(new Ui.Choice(min == 0 ? getString(R.string.sleep_off) : getString(R.string.sleep_minutes, min), null,
                    min == 0 && off, () -> setSleep(min)));
        }
        Ui.sheet(this, getString(R.string.sleep_title), out);
    }

    /** Let the user pick the folder with the station packs. */
    private void pickFolder() {
        try {
            startActivityForResult(SettingsActivity.folderPicker(), REQ_PICK);
        } catch (RuntimeException e) {
            AppLog.e("folder picker", e);
            Toast.makeText(this, getString(R.string.folder_error, e.getMessage()), Toast.LENGTH_LONG).show();
        }
    }

    private void reload() {
        PackStore.refresh(this, () -> {
            Catalog c = PackStore.get(this);
            Toast.makeText(this, getString(R.string.reloaded, c.stations.size(), c.podcasts.size(), c.problems.size()), Toast.LENGTH_SHORT).show();
        });
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode == REQ_PICK && resultCode == RESULT_OK) SettingsActivity.useFolder(this, data);
    }

    // ------------------------------------------------------------------------------------------ refresh
    private static void set(TextView t, String s) {
        if (!s.contentEquals(t.getText())) t.setText(s);
    }

    private void update() {
        ticks++;
        if (alarms != null && ticks % 20 == 0) alarms.tick();
        if (alarmChip != null && (ticks == 1 || ticks % 20 == 0)) {
            long at = Alarms.nextAt(this);
            alarmChip.setVisibility(at == 0 ? View.GONE : View.VISIBLE);
            if (at != 0) set(alarmHint, getString(R.string.alarm_chip, Ui.until(this, at, System.currentTimeMillis())));
        }
        if (podcastList != null) podcastList.update(service);
        if (scoreList != null) scoreList.update(service);
        if (musicList != null) musicList.update(service);
        if (stations == null || !anyPack()) return;
        RadioService s = service;
        int state = s == null ? RadioService.STOPPED : s.state;
        boolean active = s != null && state != RadioService.STOPPED;
        boolean playing = active && state == RadioService.PLAYING;
        Library.Station on = demandOn();
        boolean demand = on != null, pod = demand && on.score == null && !on.music;
        int cur = active && !demand ? Catalog.indexOf(stations, s.stationName) : -1;
        boolean area = podcastArea();
        Library.Station st = demand ? on : area ? resumable() : scoreArea() || musicArea() ? null : shownStation();
        Library.Station look = demand ? on.coverOf(s.episodeIndex()) : st;           // a queue of songs changes its picture
        if (mini != null) {
            mini.setVisibility(st == null ? View.GONE : View.VISIBLE);
            miniNext.setVisibility(area ? View.GONE : View.VISIBLE);
        }
        if (mini != null && st != null) {
            if (look != miniShown) {
                miniShown = look;
                miniLogo.setImageBitmap(Logos.get(look, 128));
                GradientDrawable bg = Ui.rounded(this, Logos.color(look).tint, 20);
                mini.setBackground(Ui.ripple(bg, Ui.rounded(this, Color.WHITE, 20)));
            }
            String name = Ui.nameOf(this, st);
            int mixTotal = active && s != null ? s.mixTotal() : 0;
            boolean mixing = mixTotal > 0;
            if (miniSpinner != null) {
                miniSpinner.setVisibility(mixing ? View.VISIBLE : View.GONE);
                miniSpinnerBg.setVisibility(mixing ? View.VISIBLE : View.GONE);
            }
            set(miniTitle, !active ? name : s.title.isEmpty() ? getString(R.string.loading) : s.title);
            if (area && heardCache == null) heardCache = new Heard(this);
            int go = area ? heardCache.resumeAt(st) : -1;
            set(miniSub, mixing ? getString(R.string.mixing_stems, s.mixDone(), mixTotal)
                    : area ? (go < 0 ? getString(R.string.podcast_all_heard) : getString(R.string.podcast_continue, go + 1))
                    : !active ? getString(R.string.tap_play)
                    : s.artist.isEmpty() ? name : name + " • " + s.artist);
            if (miniPlaying == null || miniPlaying != playing) {
                miniPlaying = playing;
                miniToggle.setImageResource(playing ? R.drawable.ic_pause : R.drawable.ic_play);
            }
            miniToggle.setContentDescription(getString(playing ? R.string.act_pause : pod || area ? R.string.act_resume : R.string.act_play));
            double len = demand ? s.duration() : active && s.itemStart > 0 ? Math.max(1.0, s.itemEnd - s.itemStart) : 0;
            double at = demand ? s.position() : len > 0 ? Math.max(0, System.currentTimeMillis() / 1000.0 - s.itemStart) : 0;
            miniBar.setProgress(len > 0 ? (int) Math.min(1000, 1000 * at / len) : 0);
            miniBar.setVisibility(active ? View.VISIBLE : View.INVISIBLE);
            if (pod != miniPodcast) {                       // a podcast goes forward, the radio to the next station
                miniPodcast = pod;
                miniNext.setImageResource(pod ? R.drawable.ic_forward : R.drawable.ic_next);
                miniNext.setContentDescription(getString(pod ? R.string.act_forward : R.string.act_next));
            }
        }
        if (playerOpen) switchPlayer();
        if (playerOpen && overlay == episodePlayer && demand) episodePlayer.show(st, s);
        else if (playerOpen && overlay == player && player != null) player.show(shownStation(), s);
        if (adapter != null) {
            adapter.setCurrent(cur, playing);
            if (cur >= 0 && cur != scrolledTo) {                       // keep the station on air in view
                if (cur < grid.getFirstVisiblePosition() || cur > grid.getLastVisiblePosition()) grid.smoothScrollToPosition(cur);
                scrolledTo = cur;
            }
        }
    }

    // ------------------------------------------------------------------------------------------ station tiles
    /** The logos are the stations; a frame in the station's colour and dancing bars mark the one on air. */
    private final class StationAdapter extends BaseAdapter {
        private int current = -1;
        private boolean playing;
        private Ui.EqView eq;                                          // the dancing bars of the station on air

        void setCurrent(int c, boolean isPlaying) {
            if (c != current) {
                current = c;
                playing = isPlaying;
                notifyDataSetChanged();
            } else if (isPlaying != playing) {
                playing = isPlaying;
                if (eq != null) eq.setDancing(isPlaying);
            }
        }

        @Override
        public int getCount() {
            return stations.size();
        }

        @Override
        public Object getItem(int i) {
            return stations.get(i);
        }

        @Override
        public long getItemId(int i) {
            return i;
        }

        @Override
        public View getView(int i, View convert, ViewGroup parent) {
            Library.Station st = stations.get(i);
            boolean on = i == current;
            LinearLayout tile = new LinearLayout(MainActivity.this);
            tile.setOrientation(LinearLayout.VERTICAL);
            tile.setPadding(0, 0, 0, dp(2));
            tile.setContentDescription(st.name);
            tile.setBackground(Ui.ripple(null, Ui.rounded(MainActivity.this, Color.WHITE, 20)));
            tile.setLayoutParams(new AbsListView.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

            FrameLayout box = new FrameLayout(MainActivity.this);
            box.setPadding(dp(4), dp(4), dp(4), dp(4));
            if (on) {
                GradientDrawable ring = Ui.rounded(MainActivity.this, Color.TRANSPARENT, 20);
                ring.setStroke(dp(3), Logos.color(st).light);
                box.setBackground(ring);
            }
            box.addView(Ui.logo(MainActivity.this, Logos.get(st, 256), 16),
                    new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
            if (on) {
                FrameLayout badge = new FrameLayout(MainActivity.this);
                badge.setBackground(Ui.rounded(MainActivity.this, 0xE615122A, 9));
                badge.setPadding(dp(7), dp(6), dp(7), dp(6));
                eq = new Ui.EqView(MainActivity.this, Logos.color(st).light);
                eq.setDancing(playing);
                badge.addView(eq, new FrameLayout.LayoutParams(dp(14), dp(12)));
                FrameLayout.LayoutParams lp = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
                lp.gravity = Gravity.BOTTOM | Gravity.END;
                lp.setMargins(0, 0, dp(6), dp(6));
                box.addView(badge, lp);
            }
            tile.addView(box);

            TextView name = Ui.strong(MainActivity.this, st.name, 12, on ? Logos.color(st).light : Ui.TEXT);
            name.setGravity(Gravity.CENTER_HORIZONTAL);
            name.setLines(2);
            name.setEllipsize(android.text.TextUtils.TruncateAt.END);
            name.setPadding(dp(4), dp(3), dp(4), 0);
            tile.addView(name);
            return tile;
        }
    }
}
