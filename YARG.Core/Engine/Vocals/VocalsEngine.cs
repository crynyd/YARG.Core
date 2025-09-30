using System;
using System.Collections.Generic;
using System.Linq;
using YARG.Core.Chart;
using YARG.Core.Logging;

namespace YARG.Core.Engine.Vocals
{
    public abstract class VocalsEngine :
        BaseEngine<VocalNote, VocalsEngineParameters, VocalsStats>
    {
        protected const int POINTS_PER_PERCUSSION = 100;

        public delegate void TargetNoteChangeEvent(VocalNote targetNote);

        public delegate void PhraseHitEvent(double hitPercentAfterParams, bool fullPoints);

        public TargetNoteChangeEvent? OnTargetNoteChanged;

        public Action<bool>? OnSing;
        public Action<bool>? OnHit;

        public PhraseHitEvent? OnPhraseHit;

        /// <summary>
        /// Whether or not the player/bot has hit their mic in the current update.
        /// </summary>
        protected bool HasHit;

        /// <summary>
        /// Whether or not the player/bot sang in the current update.
        /// </summary>
        protected bool HasSang;

        /// <summary>
        /// The last time we checked for "Honmoon" WLED updates.
        /// </summary>
        protected double LastHonmoonUpdateTime;

        /// <summary>
        /// The "Honmoon" WLED palette index as of the last update.
        /// </summary>
        protected int LastHonmoonPalette;

        /// <summary>
        /// The "Honmoon" WLED effect speed as of the last update.
        /// </summary>
        protected int LastHonmoonSpeed;

        // The Honmoon trigger!
        public event Action<int, int>? OnHonmoonUpdate;

        /// <summary>
        /// Timestamp for when the chart ends, for tracking progress for Honmoon updates.
        /// </summary>
        public double ChartEndTime { get; set; }

        /// <summary>
        /// The float value for the last pitch sang (as a MIDI note).
        /// </summary>
        public float PitchSang { get; protected set; }

        /// <summary>
        /// The amount of ticks in the current phrase.
        /// </summary>
        public uint? PhraseTicksTotal { get; protected set; }

        /// <summary>
        /// The amount of ticks hit in the current phrase.
        /// This is a decimal since you can get fractions of a point for singing slightly off.
        /// </summary>
        public double PhraseTicksHit { get; protected set; }

        /// <summary>
        /// The last tick where there was a successful sing input.
        /// </summary>
        public uint LastSingTick { get; protected set; }

        protected VocalsEngine(InstrumentDifficulty<VocalNote> chart, SyncTrack syncTrack,
            VocalsEngineParameters engineParameters, bool isBot)
            : base(chart, syncTrack, engineParameters, false, isBot)
        {
        }

        public override void Reset(bool keepCurrentButtons = false)
        {
            HasSang = false;
            PitchSang = 0f;

            PhraseTicksTotal = null;
            PhraseTicksHit = 0;

            LastSingTick = 0;

            LastHonmoonPalette = 0;
            LastHonmoonSpeed = 18;
            LastHonmoonUpdateTime = 0.0;

            base.Reset(keepCurrentButtons);
        }

        public void BuildCountdownsFromSelectedPart()
        {
            // Vocals selected, build countdowns from solo vocals line only
            GetWaitCountdowns(Notes);
        }

        public void BuildCountdownsFromAllParts(List<VocalsPart> allParts)
        {
            // Get notes from all available vocals parts
            var allNotes = new List<VocalNote>();

            for (int p = 0; p < allParts.Count; p++)
            {
                allNotes.AddRange(allParts[p].CloneAsInstrumentDifficulty().Notes);
            }

            if (allParts.Count > 1)
            {
                // Sort combined list by Note time
                allNotes.Sort((a, b) => (int) (a.Tick - b.Tick));
            }

            GetWaitCountdowns(allNotes);
        }

        protected override void GenerateQueuedUpdates(double nextTime)
        {
            base.GenerateQueuedUpdates(nextTime);
            var previousTime = CurrentTime;

            // For bots, queue up updates every approximate vocal input frame to simulate
            // a stream of inputs. Make sure that the previous time has been properly set.
            if (IsBot && previousTime > 0.0)
            {
                double timeForFrame = 1.0 / EngineParameters.ApproximateVocalFps;
                int nextUpdateIndex = (int) Math.Floor(previousTime / timeForFrame) + 1;
                double nextUpdateTime = nextUpdateIndex * EngineParameters.ApproximateVocalFps;

                for (double time = nextUpdateTime; time < nextTime; time += timeForFrame)
                {
                    QueueUpdateTime(time, "Bot Input");
                }
            }
        }

        protected override void HitNote(VocalNote note)
        {
            note.SetHitState(true, false);

            if (note.IsPercussion)
            {
                AddScore(note);
                OnNoteHit?.Invoke(NoteIndex, note);
            }
            else
            {
                if (note.IsStarPower)
                {
                    AwardStarPower(note);
                    EngineStats.StarPowerPhrasesHit++;
                }

                if (note.IsSoloStart)
                {
                    StartSolo();
                }

                if (IsSoloActive)
                {
                    Solos[CurrentSoloIndex].NotesHit++;
                }

                if (note.IsSoloEnd)
                {
                    EndSolo();
                }

                // If there aren't any ticks in the phrase, then don't add
                // any score or update the multiplier.
                var ticks = GetTicksInPhrase(note);
                if (ticks != 0)
                {
                    IncrementCombo();

                    AddScore(note);

                    UpdateMultiplier();
                }

                // No matter what, we still wanna count this as a phrase hit though
                EngineStats.NotesHit++;

                OnNoteHit?.Invoke(NoteIndex, note);

                // I want to call base.HitNote here, but I have no idea how vocals handles hit state so I'm scared to
                NoteIndex++;
            }
        }

        protected override void MissNote(VocalNote note)
        {
            if (note.IsPercussion)
            {
                note.SetMissState(true, false);
                OnNoteMissed?.Invoke(NoteIndex, note);
            }
            else
            {
                MissNote(note, 0);
            }
        }

        protected void MissNote(VocalNote note, double hitPercent)
        {
            note.SetMissState(true, false);

            if (note.IsStarPower)
            {
                StripStarPower(note);
            }

            if (note.IsSoloEnd)
            {
                EndSolo();
            }
            if (note.IsSoloStart)
            {
                StartSolo();
            }

            ResetCombo();

            AddPartialScore(hitPercent);

            UpdateMultiplier();

            OnNoteMissed?.Invoke(NoteIndex, note);

            // I want to call base.MissNote here, but I have no idea how vocals handles miss state so I'm scared to
            NoteIndex++;
        }

        /// <summary>
        /// Checks if the given vocal note can be hit with the current input
        /// </summary>
        /// <param name="note">The note to attempt to hit.</param>
        /// <param name="hitPercent">The hit percent of the note (0 to 1).</param>
        protected abstract bool CanVocalNoteBeHit(VocalNote note, out float hitPercent);

        /// <returns>
        /// Gets the amount of ticks in the phrase.
        /// </returns>
        protected static uint GetTicksInPhrase(VocalNote phrase)
        {
            uint totalTime = 0;
            foreach (var phraseNote in phrase.ChildNotes)
            {
                if (phraseNote.IsPercussion)
                {
                    continue;
                }

                totalTime += phraseNote.TotalTickLength;
            }

            return totalTime;
        }

        /// <returns>
        /// The note in the specified <paramref name="phrase"/> at the specified song <paramref name="tick"/>.
        /// </returns>
        protected static VocalNote? GetNoteInPhraseAtSongTick(VocalNote phrase, uint tick)
        {
            return phrase
                .ChildNotes
                .FirstOrDefault(phraseNote =>
                    !phraseNote.IsPercussion &&
                    tick >= phraseNote.Tick &&
                    tick <= phraseNote.TotalTickEnd);
        }

        protected static VocalNote? GetNextPercussionNote(VocalNote phrase, uint tick)
        {
            foreach (var note in phrase.ChildNotes)
            {
                // Skip sang vocal notes
                if (!note.IsPercussion && note.Tick < tick)
                {
                    continue;
                }

                // Skip hit/missed percussion notes
                if (note.IsPercussion && (note.WasHit || note.WasMissed))
                {
                    continue;
                }

                // If the next note in the phrase is not a percussion note, then
                // we can't hit the note until the note before it is done.
                if (!note.IsPercussion)
                {
                    return null;
                }

                // Otherwise, we found it!
                return note;
            }

            return null;
        }

        protected override void AddScore(VocalNote note)
        {
            if (note.IsPercussion)
            {
                AddScore(POINTS_PER_PERCUSSION);
                EngineStats.NoteScore += POINTS_PER_PERCUSSION;
            }
            else
            {
                AddScore(EngineParameters.PointsPerPhrase);
                EngineStats.NoteScore += EngineParameters.PointsPerPhrase;
            }
        }

        protected override void AddScore(int score)
        {
            base.AddScore(score);

            if (CurrentTime - LastHonmoonUpdateTime > 0.5)
            {
                UpdateHonmoon();
            }
        }

        protected void AddPartialScore(double hitPercent)
        {
            int score = (int) Math.Round(EngineParameters.PointsPerPhrase * hitPercent);
            AddScore(score);
        }

        protected override void UpdateMultiplier()
        {
            EngineStats.ScoreMultiplier = Math.Min(EngineStats.Combo + 1, 4);

            if (EngineStats.IsStarPowerActive)
            {
                EngineStats.ScoreMultiplier *= 2;
            }
        }

        protected sealed override int CalculateBaseScore()
        {
            double score = 0;
            int combo = 0;
            int multiplier;
            double weight;
            foreach (var note in Notes.Where(note => note.ChildNotes.Any()))
            {
                // Get the current multiplier given the current combo
                multiplier = Math.Min(combo + 1, BaseParameters.MaxMultiplier);

                // invert it to calculate leniency
                weight = 1.0 * multiplier / BaseParameters.MaxMultiplier;
                score += weight * EngineParameters.PointsPerPhrase;
                combo++;
            }

            YargLogger.LogDebug($"[Vocals] Base score: {score}, Max Combo: {combo}");
            return (int) Math.Round(score);
        }

        protected override bool CanSustainHold(VocalNote note) => throw new InvalidOperationException();

        public void UpdateHonmoon()
        {
            double percentSongCompleted = GetSongProgress();

            YargLogger.LogTrace($"We are {percentSongCompleted*100.0}% through the song!");
            if (percentSongCompleted < 0.00001)
                return;

            // Use bestPaletteThreshold = sqrt(0.90 - percentSongCompleted) + 0.1
            // (w/ protections for x > 0.9) to find "score threshold for best palette"
            double bestPaletteThreshold = 0.0;
            double paletteProgress = 0.0;
            if (percentSongCompleted < 0.90)
            {
                bestPaletteThreshold = Math.Sqrt(0.90 - percentSongCompleted) + 0.1;
                paletteProgress = EngineStats.Percent / bestPaletteThreshold;
            }
            else
            {
                paletteProgress = 1.0;
            }

            // Based on percentSongCompleted, use our Engine's threshold parameters
            // to select which palette is the "best"
            int bestPaletteIndex = 0;
            for (int i = 0; i < EngineParameters.HonmoonThresholds.Length; i++)
            {
                if (percentSongCompleted >= EngineParameters.HonmoonThresholds[i])
                    bestPaletteIndex = i;
                else
                    break;
            }

            // Interp "percent of ticks hit" (in the Engine already as Percent)
            // between 0 and our calculated threshold, then round down, to get
            // our appropriate color palette index
            int paletteChoice = (int)Math.Floor(paletteProgress * bestPaletteIndex);
            paletteChoice = Math.Clamp(paletteChoice, 0, bestPaletteIndex);

            // Use "percent through the song" to interp between speeds of 18 and 220
            int effectSpeed = (int)Math.Round(18 + percentSongCompleted * (220 - 18));

            // Have to kick execution back out of the engine for Unity stuff
            if (effectSpeed != LastHonmoonSpeed || paletteChoice != LastHonmoonPalette)
            {
                YargLogger.LogFormatDebug("Sending Honmoon WLEDs a speed of {0} and palette of {1}", effectSpeed, paletteChoice);
                // Sorry for this hack--palettes actually range backward starting at 250
                OnHonmoonUpdate?.Invoke(250 - paletteChoice, effectSpeed);
                LastHonmoonPalette = paletteChoice;
                LastHonmoonSpeed = effectSpeed;
            }
        }

        private double GetSongProgress()
        {
            if (ChartEndTime <= 0) return 0.0;
            double adjustedTime = CurrentTime;
            if (adjustedTime < 0) adjustedTime = 0;
            return Math.Clamp(adjustedTime / ChartEndTime, 0.0, 1.0);
        }
    }
}
