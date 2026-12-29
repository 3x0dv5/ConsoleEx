// -----------------------------------------------------------------------
// ConsoleEx - A simple console window system for .NET Core
//
// Author: Nikolaos Protopapas
// Email: nikolaos.protopapas@gmail.com
// License: MIT
// -----------------------------------------------------------------------

using System.Drawing;

namespace SharpConsoleUI.Drivers.Input
{
	/// <summary>
	/// Reads raw bytes from Unix stdin (fd 0) and dispatches parsed events.
	/// Replaces Console.ReadKey-based InputLoop on Unix platforms to eliminate
	/// the echo leak caused by .NET's per-keystroke tcsetattr toggling.
	/// </summary>
	internal class UnixStdinReader : IDisposable
	{
		private const int ReadBufferSize = 256;
		private const int EscTimeoutMs = 50; // vim/tmux convention for ESC vs ESC-prefix

		private readonly Stream _stdin;
		private readonly AnsiInputParser _parser;
		private readonly Func<int, bool>? _waitForInput;

		// Mouse state. Only what is needed to repeat a held button; clicks and
		// double-clicks are derived once, upstream, by MouseGestureRecognizer.

		/// <summary>The auto-repeat for a held button, shared with the Windows path.</summary>
		private readonly ContinuousPress _continuousPress = new();
		private readonly object _mouseStateLock = new();
		private MouseFlags _lastMouseButtonPressed;
		private Point _lastMousePoint;

		/// <summary>Initializes a new instance of the <see cref="UnixStdinReader"/> class.</summary>
		/// <param name="stdin">The stream to read raw bytes from.</param>
		/// <param name="parser">The parser that turns the bytes into events.</param>
		/// <param name="waitForInput">
		/// Waits up to the given milliseconds and returns true when a read will not block. When given, the reader
		/// only reads after it returned true, so a cancelled reader never sits in a read and takes no byte that
		/// belongs to whoever uses the terminal next. When null, the reader blocks in the read itself.
		/// </param>
		public UnixStdinReader(Stream stdin, AnsiInputParser parser, Func<int, bool>? waitForInput = null)
		{
			_waitForInput = waitForInput;
			_stdin = stdin ?? throw new ArgumentNullException(nameof(stdin));
			_parser = parser ?? throw new ArgumentNullException(nameof(parser));
		}

		/// <summary>
		/// Blocking read loop that reads from stdin and dispatches events.
		/// Runs on a dedicated background thread.
		/// </summary>
		/// <remarks>Supply the transition callback when the parser reports activation key releases.</remarks>
		/// <param name="cancellationToken">Stops the loop when the driver shuts down.</param>
		/// <param name="onKey">Receives ordinary keystrokes.</param>
		/// <param name="onMouse">Receives mouse flags and the terminal position.</param>
		/// <param name="onPaste">Receives each bracketed paste as a single string.</param>
		/// <param name="continuousButtonPressedHandler">Handles held mouse buttons.</param>
		/// <param name="onFocus">Receives optional terminal focus notifications.</param>
		/// <param name="onUnknown">Receives unrecognised escape sequences if supplied.</param>
		/// <param name="onError">Receives errors from input handlers if supplied.</param>
		/// <param name="onTransition">Routes Enter and Space phases separately. Without it only presses and repeats go to onKey.</param>
		public void ReadLoop(
			CancellationToken cancellationToken,
			Action<ConsoleKeyInfo> onKey,
			Action<List<MouseFlags>, Point> onMouse,
			Action<string> onPaste,
			Action<MouseFlags, Point> continuousButtonPressedHandler,
			Action<bool>? onFocus = null,
			Action<byte[]>? onUnknown = null,
			Action<Exception>? onError = null,
			Action<KeyInputEvent>? onTransition = null)
		{
			var buffer = new byte[ReadBufferSize];
			var dispatch = new InputDispatch(cancellationToken, onKey, onPaste, onFocus, onUnknown, onError,
				onTransition, mouse => DispatchMouse(mouse, onMouse, continuousButtonPressedHandler));
			try
			{
				while (WaitUntilReadable(cancellationToken))
				{
					int bytesRead = ReadNext(buffer);
					if (bytesRead <= 0) break;

					dispatch.Deliver(_parser.Parse(buffer.AsSpan(), bytesRead));
					ReadEscapeSequences(buffer, cancellationToken, dispatch);
					if (dispatch.HasPendingRelease) WaitForRepeat(dispatch, cancellationToken);
				}

				dispatch.FlushRelease();
			}
			finally
			{
				// What was typed may be a secret. Clear it even on a failed read.
				Array.Clear(buffer);
			}
		}

		private int ReadNext(byte[] buffer)
		{
			try { return _stdin.Read(buffer, 0, buffer.Length); }
			catch (OperationCanceledException) { return 0; }
			catch (ObjectDisposedException) { return 0; }
			catch (IOException) { return 0; }
		}

		private void ReadEscapeSequences(byte[] buffer, CancellationToken token, InputDispatch dispatch)
		{
			// A follow-up read can itself end in ESC. Keep resolving it until the parser
			// has a complete sequence or times out and delivers the standalone Escape.
			while (_parser.IsAwaitingFollowUp && !token.IsCancellationRequested)
			{
				int count = ReadEscapeContinuation(buffer, token, dispatch);
				dispatch.Deliver(count > 0 ? _parser.Parse(buffer.AsSpan(), count) : _parser.Flush());
			}
		}

		private int ReadEscapeContinuation(byte[] buffer, CancellationToken token, InputDispatch dispatch)
		{
			try
			{
				return ReadFollowUp(buffer, token, () => dispatch.Deliver(_parser.Flush()));
			}
			catch (Exception)
			{
				// The stream closed or the reader was cancelled during the wait.
				return 0;
			}
		}

		private void WaitForRepeat(InputDispatch dispatch, CancellationToken token)
		{
			// Konsole can split the synthetic release and its repeat across two reads.
			if (token.IsCancellationRequested) return;
			if (_waitForInput == null || !_waitForInput(Configuration.ControlDefaults.KeyRepeatPairTimeoutMs))
				dispatch.FlushRelease();
		}

		private void DispatchMouse(MouseInputEvent mouse, Action<List<MouseFlags>, Point> onMouse,
			Action<MouseFlags, Point> continuousButtonPressedHandler)
		{
			var flags = ProcessMouseEvent(mouse.Flags, mouse.Position, onMouse, continuousButtonPressedHandler);
			if (flags is { Count: > 0 }) onMouse(flags, mouse.Position);
		}

		// Pending releases belong to one read loop, even if the same reader is used again.
		private sealed class InputDispatch(
			CancellationToken token,
			Action<ConsoleKeyInfo> onKey,
			Action<string> onPaste,
			Action<bool>? onFocus,
			Action<byte[]>? onUnknown,
			Action<Exception>? onError,
			Action<KeyInputEvent>? onTransition,
			Action<MouseInputEvent> onMouse)
		{
			private KeyInputEvent? _pendingRelease;
			internal bool HasPendingRelease => _pendingRelease != null;

			/// <summary>Delivers a parsed batch in arrival order, retaining a possible Konsole release.</summary>
			/// <remarks>Use after each read or parser timeout. Cancellation stops delivery immediately.</remarks>
			/// <param name="events">The parser output in stream order, including any mouse or paste events.</param>
			internal void Deliver(List<InputEvent> events)
			{
				foreach (var input in events)
				{
					if (token.IsCancellationRequested) break;
					DeliverNext(input);
				}
			}

			private void DeliverNext(InputEvent input)
			{
				if (IsPairedRepeat(input)) _pendingRelease = null;
				else FlushRelease();

				if (input is KeyInputEvent { Phase: KeyPhase.Up } release)
					_pendingRelease = release;
				else
					DispatchOne(input);
			}

			private bool IsPairedRepeat(InputEvent input) =>
				input is KeyInputEvent { Phase: KeyPhase.Repeat } repeat &&
				_pendingRelease?.KeyInfo.Key == repeat.KeyInfo.Key;

			/// <summary>Delivers the buffered release unless the reader has stopped.</summary>
			/// <remarks>Flush before an unrelated event, after the repeat timeout or at end of input.</remarks>
			internal void FlushRelease()
			{
				if (_pendingRelease is not { } release || token.IsCancellationRequested) return;
				_pendingRelease = null;
				DispatchOne(release);
			}

			private void DispatchOne(InputEvent input)
			{
				// A failing application handler must not stop the only thread reading stdin.
				try { Route(input); }
				catch (Exception ex) { onError?.Invoke(ex); }
			}

			private void Route(InputEvent input)
			{
				switch (input)
				{
					case KeyInputEvent key: DispatchKey(key); break;
					case MouseInputEvent mouse: onMouse(mouse); break;
					case PasteInputEvent paste: onPaste(paste.Text); break;
					default: DispatchReport(input); break;
				}
			}

			private void DispatchKey(KeyInputEvent key)
			{
				if (key.Phase != KeyPhase.Legacy && onTransition != null)
					onTransition(key);
				else if (key.Phase != KeyPhase.Up)
					onKey(key.KeyInfo);
			}

			private void DispatchReport(InputEvent input)
			{
				switch (input)
				{
					case FocusInputEvent focus when onFocus != null: onFocus(focus.Focused); break;
					case UnknownSequenceEvent unknown when onUnknown != null: onUnknown(unknown.Data); break;
				}
			}
		}

		/// <summary>Waits until the next read may run.</summary>
		/// <param name="cancellationToken">Ends the wait.</param>
		/// <returns>False when the reader was cancelled, in which case nothing must be read.</returns>
		private bool WaitUntilReadable(CancellationToken cancellationToken)
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				if (_waitForInput == null)
					return true;

				if (_waitForInput(Configuration.SystemDefaults.InputReaderPollMs))
					return !cancellationToken.IsCancellationRequested;
			}

			return false;
		}

		/// <summary>Reads what follows a trailing ESC, giving it <see cref="EscTimeoutMs"/> to arrive.</summary>
		/// <param name="buffer">Receives the bytes.</param>
		/// <param name="cancellationToken">Ends the wait.</param>
		/// <param name="onTimeout">
		/// Called when the window elapses while a read without a readiness wait is still pending.
		/// </param>
		/// <returns>The number of bytes read, or zero when nothing followed.</returns>
		private int ReadFollowUp(byte[] buffer, CancellationToken cancellationToken, Action onTimeout)
		{
			if (_waitForInput != null)
			{
				bool readable = _waitForInput(EscTimeoutMs) && !cancellationToken.IsCancellationRequested;
				return readable ? _stdin.Read(buffer, 0, buffer.Length) : 0;
			}

			var readTask = _stdin.ReadAsync(buffer, 0, buffer.Length, cancellationToken);
			if (!readTask.Wait(EscTimeoutMs))
				onTimeout();

			return readTask.GetAwaiter().GetResult();
		}

		/// <summary>
		/// Reports what the terminal said, and nothing else.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Clicks, double-clicks, triple-clicks and drags are NOT derived here. They
		/// are gestures - judgements about timing and position - and they are made
		/// once, for every platform, by <c>MouseGestureRecognizer</c> in the input
		/// coordinator. This method only reports presses, releases, motion and wheel.
		/// </para>
		/// <para>
		/// This used to be a ~130-line state machine mirroring SequenceHelper's, with
		/// five pieces of state and two background expiry timers. Having two copies of
		/// that logic meant they could disagree, and they did. Worse, a press inside
		/// the click window was REPLACED by the derived double-click rather than
		/// accompanied by it, so a control watching for presses silently lost half of
		/// a fast click run.
		/// </para>
		/// <para>
		/// The continuous-press loop stays, because it is not a gesture: it is the
		/// terminal's missing auto-repeat, and only the thing reading stdin knows a
		/// button is still physically down.
		/// </para>
		/// </remarks>
		private List<MouseFlags>? ProcessMouseEvent(
			List<MouseFlags> rawFlags,
			Point position,
			Action<List<MouseFlags>, Point> onMouse,
			Action<MouseFlags, Point> continuousButtonPressedHandler)
		{
			// The BUTTON flag, not rawFlags[0]: AnsiInputParser prepends modifier flags
			// (ButtonShift/ButtonAlt/ButtonCtrl) before the button, so rawFlags[0] is the
			// modifier whenever one is held.
			var buttonState = ExtractButtonState(rawFlags);

			if (buttonState == MouseFlags.Button1Pressed ||
				buttonState == MouseFlags.Button2Pressed ||
				buttonState == MouseFlags.Button3Pressed)
			{
				bool alreadyDown;
				lock (_mouseStateLock)
				{
					alreadyDown = _lastMouseButtonPressed == buttonState;
					_lastMouseButtonPressed = buttonState;
					_lastMousePoint = position;
				}

				// A second press of a button already held is the terminal repeating
				// itself mid-drag; one repeat loop is enough.
				if (!alreadyDown)
				{
					StartContinuousPress(buttonState, continuousButtonPressedHandler);
				}

				return new List<MouseFlags>(rawFlags);
			}

			if (buttonState == MouseFlags.Button1Released ||
				buttonState == MouseFlags.Button2Released ||
				buttonState == MouseFlags.Button3Released)
			{
				_continuousPress.End(ContinuousPress.PressFor(buttonState));
				lock (_mouseStateLock) _lastMouseButtonPressed = 0;
				return new List<MouseFlags>(rawFlags);
			}

			// Motion keeps the last point current so a held button repeats at the
			// pointer's position rather than where it went down.
			if (rawFlags.Contains(MouseFlags.ReportMousePosition))
			{
				lock (_mouseStateLock) _lastMousePoint = position;

				// So a held button repeats where the pointer is now.
				_continuousPress.Moved(position);
			}

			return new List<MouseFlags>(rawFlags);
		}

		/// <summary>
		/// Repeats a held button so it keeps scrolling, which a terminal never does.
		/// </summary>
		/// <summary>Stops the auto-repeat when the reader is finished with.</summary>
		/// <remarks>
		/// The repeat outlives a single event by design, so something has to end
		/// it when the reader does. Without this a loop started by the last press
		/// before shutdown would go on calling a handler whose driver is gone.
		/// </remarks>
		public void Dispose() => _continuousPress.Dispose();

		/// <summary>Starts the auto-repeat for a held button.</summary>
		/// <remarks>
		/// The loop itself lives in <see cref="ContinuousPress"/>, shared with the
		/// Windows path. This copy used to be a bare unawaited <c>Task.Run</c>
		/// with no cancellation, which leaked three ways: a driver shutting down
		/// mid-press spun forever against a dead handler, a missed release stacked
		/// a second loop on the first, and nothing could stop either.
		/// </remarks>
		private void StartContinuousPress(
			MouseFlags button, Action<MouseFlags, Point> continuousButtonPressedHandler)
		{
			Point at;
			lock (_mouseStateLock) at = _lastMousePoint;

			_continuousPress.Begin(button, at, continuousButtonPressedHandler);
		}

		/// <summary>
		/// Returns the button flag from a raw SGR flag set, ignoring any modifier flags that precede it.
		/// </summary>
		private static MouseFlags ExtractButtonState(List<MouseFlags> rawFlags)
		{
			for (int i = 0; i < rawFlags.Count; i++)
			{
				if (!IsModifier(rawFlags[i]))
					return rawFlags[i];
			}
			return (MouseFlags)0;
		}



		private static bool IsModifier(MouseFlags flag) =>
			flag == MouseFlags.ButtonShift || flag == MouseFlags.ButtonAlt || flag == MouseFlags.ButtonCtrl;




	}
}
