package org.awctool.radio

import android.app.Activity
import android.content.Context
import android.text.Editable
import android.text.InputType
import android.text.TextWatcher
import android.view.Gravity
import android.view.ViewGroup
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.EditText
import android.widget.ImageView
import android.widget.LinearLayout

/** Rounded search input bar with clear button. */
internal class SearchField(
    private val activity: Activity,
    hint: Int,
    words: String,
    listener: Listener
) : LinearLayout(activity) {

    fun interface Listener {
        fun typed(words: String)
    }

    private val field: EditText

    init {
        gravity = Gravity.CENTER_VERTICAL
        background = Ui.rounded(activity, Ui.SURFACE, 26f)
        setPadding(Ui.dp(activity, 16f), 0, Ui.dp(activity, 4f), 0)
        val glass = ImageView(activity).apply {
            setImageResource(R.drawable.ic_search)
            setColorFilter(Ui.MUTED)
        }
        addView(glass, LayoutParams(Ui.dp(activity, 20f), Ui.dp(activity, 20f)))
        field = EditText(activity).apply {
            setHint(hint)
            setHintTextColor(Ui.MUTED)
            setTextColor(Ui.TEXT)
            textSize = 15f
            isSingleLine = true
            background = null
            setPadding(Ui.dp(activity, 12f), 0, Ui.dp(activity, 8f), 0)
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            imeOptions = EditorInfo.IME_ACTION_SEARCH or EditorInfo.IME_FLAG_NO_EXTRACT_UI
            setText(words)
            setOnEditorActionListener { _, _, _ ->
                keyboardAway()
                true
            }
        }
        addView(field, LayoutParams(0, Ui.dp(activity, 52f), 1f))
        val clear = Ui.icon(activity, R.drawable.ic_close, activity.getString(R.string.search_clear), 44, Ui.MUTED).apply {
            setOnClickListener { field.setText("") }
            visibility = if (words.isEmpty()) INVISIBLE else VISIBLE
        }
        addView(clear, LayoutParams(Ui.dp(activity, 44f), Ui.dp(activity, 44f)))
        field.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {}
            override fun afterTextChanged(s: Editable?) {
                val txt = s?.toString() ?: ""
                clear.visibility = if (txt.isEmpty()) INVISIBLE else VISIBLE
                listener.typed(txt)
            }
        })
    }

    fun addTo(screen: LinearLayout) {
        val lp = LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            setMargins(Ui.dp(activity, 14f), 0, Ui.dp(activity, 14f), Ui.dp(activity, 6f))
        }
        screen.addView(this, lp)
    }

    fun keyboardAway() {
        val keys = activity.getSystemService(Context.INPUT_METHOD_SERVICE) as? InputMethodManager
        keys?.hideSoftInputFromWindow(field.windowToken, 0)
        field.clearFocus()
    }
}
