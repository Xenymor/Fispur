using FispurEngine.API;
using System.Runtime.CompilerServices;
using static FispurEngine.Fispur.Tunables;

namespace FispurEngine
{
    public partial class Fispur : IChessBot
    {
        Move[] killers = new Move[MAX_DEPTH];

        const int TT_SCORE = int.MaxValue;
        const int GOOD_CAPTURE_SCORE = 1_000_000;
        const int BAD_CAPTURE_SCORE = -1_000_000;
        const int BAD_CAPTURE_CUTOFF = -500_000;
        const int KILLER_SCORE = 900_000;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe int scoreMove(Board board, int ply, Move move, Move ttMove, int prevPiece, int prevTo, int sideToMove, int* hists, int index)
        {
            int hist;

            if (move.IsCapture)
            {
                hist = captureHist[getCaptureHistIndex(sideToMove, move)];
            } else
            {
                hist = quietHistory(board, move, sideToMove, prevPiece, prevTo);
            }

            hists[index] = hist;

            if (move.Equals(ttMove))
            {
                return TT_SCORE;
            }

            if (move.IsCapture)
            {
                int seeThreshold = move.IsPromotion || move.IsEnPassant ? 0 : -hist * CaptureHistSEEMult / 32_768;
                return (see(board, move, seeThreshold) ? GOOD_CAPTURE_SCORE : BAD_CAPTURE_SCORE)
                    + MvvMult * pieceVals[(int)move.CapturePieceType] / 16
                    + hist;
            }

            if (move.Equals(killers[ply]))
            {
                return KILLER_SCORE;
            }

            return hist;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        unsafe void scoreMoves(Board board, int ply, Move* moves, int* scores, int moveCount, Move ttMove, int prevPiece, int prevTo, int sideToMove, int* hists)
        {
            for (int i = 0; i < moveCount; i++)
            {
                scores[i] = scoreMove(board, ply, moves[i], ttMove, prevPiece, prevTo, sideToMove, hists, i);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static unsafe Move pickMove(Move* moves, int* scores, int i, int moveCount, int* hists)
        {
            int best = i;
            int bestVal = scores[i];
            for (int j = i + 1; j < moveCount; j++)
            {
                int v = scores[j];
                if (v > bestVal)
                {
                    best = j;
                    bestVal = v;
                }
            }

            (moves[i], moves[best]) = (moves[best], moves[i]);
            (hists[i], hists[best]) = (hists[best], hists[i]);
            scores[best] = scores[i];
            scores[i] = bestVal;

            return moves[i];
        }
    }
}