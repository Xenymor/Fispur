using FispurEngine.API;
using System;
using System.Runtime.CompilerServices;
using static FispurEngine.Fispur.Tunables;

namespace FispurEngine
{
    public partial class Fispur : IChessBot
    {
        struct PlyEntry
        {
            public int staticEval; 
            public byte pieceMoved; 
            public byte targetSquare; 
            public ushort excludedMove;
        }
        PlyEntry[] ppStack = new PlyEntry[MAX_DEPTH];

        [SkipLocalsInit]
        private unsafe int alphaBeta(Board board, int ply, int depthLeft, int alpha, int beta, bool canNull = true, bool cutNode = false)
        {
            bool inCheck = board.IsInCheck();

            if (inCheck && ply <= rootDepth * 2)
            {
                depthLeft += ONE_PLY;
            }

            if (depthLeft <= 0)
            {
                return qSearch(board, ply, alpha, beta, inCheck);
            }

            if (enterNode(ply))
            {
                return 0;
            }

            ref int corrHistEntry = ref getCorrHistEntry(board);

            ref var ppEntry = ref ppStack[ply];
            var prevPPE = ply > 0 ? ppStack[ply - 1] : default;
            var tpPrevPPE = ply > 1 ? ppStack[ply - 2] : default;

            if (ply >= MAX_DEPTH - 1)
            {
                return nnue.evaluate(board) + corrHistEntry / CorrHistGrain;
            }

            int ogAlpha = alpha;
            bool pvNode = beta > alpha + 1;

            if (ply > 0 && isDraw(board))
            {
                return 0;
            }

            bool inSE = ppEntry.excludedMove != 0;

            ulong zobrist = board.ZobristKey;
            TTEntry ttEntry = probeTT(zobrist, out bool hasEntry);
            int ttScore = hasEntry ? scoreFromTT(ttEntry.score, ply) : -INFINITY;

            if (!pvNode && !inSE && hasEntry && ply > 0 && ttEntry.depthBucketStored >= TTEntry.depthBucket(depthLeft) && isTTCutoff(ttEntry.bound, ttScore, alpha, beta))
            {
                return ttScore;
            }

            if (!inSE && !hasEntry && depthLeft >= MinIIRDepth)
            {
                depthLeft -= ONE_PLY;
            }

            int rawEval = getRawEval(board, inCheck, hasEntry, in ttEntry);
            int staticEval = correctEval(rawEval, corrHistEntry);

            int eval = staticEval;
            if (hasEntry && Math.Abs(ttScore) < MATE_BOUND)
            {
                if (ttEntry.bound == Bound.BOUND_EXACT || (ttEntry.bound == Bound.BOUND_LOWER && ttScore > eval) || (ttEntry.bound == Bound.BOUND_UPPER && ttScore < eval))
                {
                    eval = ttScore;
                }
            }

            ppEntry.staticEval = inCheck ? -INFINITY : staticEval;

            bool improving;

            if (ply >= 2 && !inCheck)
            {
                if (ply >= 4 && tpPrevPPE.staticEval == -INFINITY)
                {
                    var prevPrevPPE = ppStack[ply - 4];
                    improving = staticEval > prevPrevPPE.staticEval;
                }
                else
                {
                    improving = staticEval > tpPrevPPE.staticEval;
                }
            }
            else
            {
                improving = false;
            }

            int rfpMargin = RfpMargin * depthLeft / ONE_PLY - (improving ? RFPImpMargin : 0);

            if (!inSE && !inCheck && !pvNode && depthLeft <= RfpMaxDepth && Math.Abs(beta) < MATE_BOUND && eval >= beta + rfpMargin)
            {
                return (eval + beta) / 2;
            }

            if (!inSE && eval >= beta && !pvNode && !inCheck && canNull && depthLeft >= NMPMinDepth && beta < MATE_BOUND)
            {
                bool isPawnEndgame = board.IsWhiteToMove ? ((board.WhitePiecesBitboard ^ board.GetPieceBitboard(PieceType.Pawn, true) ^ board.GetPieceBitboard(PieceType.King, true)) == 0)
                                                         : ((board.BlackPiecesBitboard ^ board.GetPieceBitboard(PieceType.Pawn, false) ^ board.GetPieceBitboard(PieceType.King, false)) == 0);
                if (!isPawnEndgame)
                {
                    int reduction = NMPReductionB + depthLeft * NMPReductionMult / 1024 + (int)Math.Min((long)(eval - beta) * NMPEvalMult / 1024, 3 * ONE_PLY);

                    board.ForceSkipTurn();
                    ppEntry.pieceMoved = 0;
                    ppEntry.targetSquare = 1;
                    int score = -alphaBeta(board, ply + 1, depthLeft - reduction - ONE_PLY, -beta, -beta + 1, canNull: false, cutNode: !cutNode);
                    board.UndoSkipTurn();

                    if (stopSearch)
                    {
                        return 0;
                    }
                    if (score >= beta)
                    {
                        return score >= MATE_BOUND ? beta : score;
                    }
                }
            }

            int seExtension = 0;

            if (!inSE && ply <= rootDepth * 2 && hasEntry && ply > SEMinPly && depthLeft >= SEMinDepth && ttEntry.depthBucketStored >= TTEntry.depthBucket(depthLeft - SEDepthMargin) && !ttEntry.move.IsNull && (ttEntry.bound == Bound.BOUND_LOWER || ttEntry.bound == Bound.BOUND_EXACT) && Math.Abs(ttScore) < MATE_BOUND)
            {
                int sBeta = ttScore - depthLeft * SEMargin / (16 * ONE_PLY);
                ppStack[ply].excludedMove = ttEntry.move.RawValue;
                int score = alphaBeta(board, ply, (depthLeft - ONE_PLY) / 2, sBeta - 1, sBeta, canNull, cutNode);
                ppStack[ply].excludedMove = 0;

                if (stopSearch)
                {
                    return 0;
                }

                if (score < sBeta)
                {
                    if (!pvNode && score < sBeta - SEDMargin)
                    {
                        seExtension = 2 * ONE_PLY;
                    }
                    else
                    {
                        seExtension = ONE_PLY;
                    }
                }
                else if (score >= beta)
                {
                    return score;
                }
                else if (ttScore >= beta)
                {
                    seExtension = -ONE_PLY;
                }
            }

            Move* mv = stackalloc Move[218];
            Span<Move> moves = new Span<Move>(mv, 218);
            board.GetLegalMovesNonAlloc(ref moves);
            int moveCount = moves.Length;

            if (moveCount == 0)
            {
                return inCheck ? -MATE + ply : 0;
            }

            Move* srchd = stackalloc Move[moveCount];
            Span<Move> searched = new Span<Move>(srchd, moveCount);
            int searchedCount = 0;

            int sideToMove = board.IsWhiteToMove ? 0 : 1;

            int* scores = stackalloc int[moveCount];
            scoreMoves(board, ply, mv, scores, moveCount, ttEntry.move, prevPPE.pieceMoved, prevPPE.targetSquare, sideToMove);

            Move bestMove = Move.NullMove;
            int bestScore = -INFINITY;
            int fpMargin = FpMargin * depthLeft / ONE_PLY;

            for (int i = 0; i < moveCount; i++)
            {
                Move move = pickMove(mv, scores, i, moveCount);

                if (shouldPrune(board, depthLeft, alpha, inCheck, ppEntry.excludedMove, prevPPE.pieceMoved, prevPPE.targetSquare, pvNode, inSE, eval, improving, searchedCount, sideToMove, bestScore, fpMargin, move))
                {
                    continue;
                }

                int quietHist = move.IsCapture ? 0 : quietHistory(board, move, sideToMove, prevPPE.pieceMoved, prevPPE.targetSquare);

                long nodesBefore = nodes;

                makeMove(board, move, ply);

                int score;
                int baseSearchDepth = depthLeft - ONE_PLY + (move.Equals(ttEntry.move) ? seExtension : 0);

                if (searchedCount == 0)
                {
                    score = -alphaBeta(board, ply + 1, baseSearchDepth, -beta, -alpha, cutNode: !pvNode && !cutNode);
                }
                else
                {
                    int reduction = 0;
                    if (depthLeft >= LmrMinDepth && searchedCount >= LmrMinMoves && !inCheck)
                    {
                        if (!move.IsCapture && !move.IsPromotion)
                        {
                            reduction = lmrReduction(depthLeft, searchedCount) - quietHist * HHLMRMult / 1024;
                            if (cutNode)
                            {
                                reduction += CutNodeReduction;
                            }
                            if (pvNode)
                            {
                                reduction += PVNodeReduction;
                            }
                            if (ttEntry.move.IsCapture)
                            {
                                reduction += TTCaptReduction;
                            }
                        }
                        else if (!move.IsPromotion)
                        {
                            reduction = lmrCapReduction(depthLeft, searchedCount) - captureHist[getCaptureHistIndex(sideToMove, move)] * CHLMRMult / 1024;
                        }
                        if (!move.IsPromotion)
                        {
                            reduction = Math.Clamp(reduction + (improving ? 0 : ONE_PLY), 0, depthLeft);
                        }
                    }
                    score = -alphaBeta(board, ply + 1, baseSearchDepth - reduction, -(alpha + 1), -alpha, cutNode: pvNode || !cutNode);
                    if (reduction > 0 && score > alpha)
                    {
                        score = -alphaBeta(board, ply + 1, baseSearchDepth, -(alpha + 1), -alpha, cutNode: pvNode || !cutNode);
                    }
                    if (score > alpha && score < beta)
                    {
                        score = -alphaBeta(board, ply + 1, baseSearchDepth, -beta, -alpha, cutNode: false);
                    }
                }

                undoMove(board, move);

                if (ply == 0)
                {
                    rootNodes[move.StartSquare.Index * 64 + move.TargetSquare.Index] += nodes - nodesBefore;
                }

                if (stopSearch)
                    return ply == 0 ? bestScore : 0;

                if (score >= beta)
                {
                    if (!inSE)
                    {
                        int hhBonus = Math.Min(MaxHistBonus, HistBonusMult * depthLeft / ONE_PLY + HistBonusBase);
                        int contBonus = Math.Min(MaxCHistBonus, CHistBonusMult * depthLeft / ONE_PLY + CHistBonusBase);
                        int capBonus = Math.Min(CaptureMaxHistBonus, CaptureHistBonusMult * depthLeft / ONE_PLY + CaptureHistBonusBase);

                        if (!move.IsCapture)
                        {
                            updateQuietHist(board, move, sideToMove, prevPPE.pieceMoved, prevPPE.targetSquare, hhBonus, contBonus, malus: false);
                            killers[ply] = move;
                        }
                        else
                        {
                            updateCaptHist(sideToMove, move, capBonus, malus: false);
                        }

                        for (int j = 0; j < searchedCount; j++)
                        {
                            Move currMove = searched[j];

                            if (currMove.IsCapture)
                            {
                                updateCaptHist(sideToMove, currMove, capBonus, malus: true);
                            }
                            else if (!move.IsCapture)
                            {
                                updateQuietHist(board, currMove, sideToMove, prevPPE.pieceMoved, prevPPE.targetSquare, hhBonus, contBonus, malus: true);
                            }
                        }

                        storeTT(zobrist, score, depthLeft, ply, Bound.BOUND_LOWER, move, rawEval);

                        if (!inCheck && !move.IsCapture && !move.IsPromotion && Math.Abs(score) < MATE_BOUND && score > staticEval)
                        {
                            updateCorrHist(ref corrHistEntry, score, rawEval, depthLeft);
                        }
                    }

                    if (ply == 0)
                    {
                        rootBestMove = move;
                    }

                    return score;
                }

                searched[searchedCount++] = move;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestMove = move;

                    if (ply == 0)
                    {
                        rootBestMove = move;
                    }
                }
                if (score > alpha)
                {
                    alpha = score;
                    updatePV(ply, move);
                }
            }

            if (!inSE)
            {
                Bound bound = bestScore <= ogAlpha ? Bound.BOUND_UPPER : Bound.BOUND_EXACT;
                storeTT(zobrist, bestScore, depthLeft, ply, bound, bestMove, rawEval);
                if (!inCheck && !bestMove.IsCapture && !bestMove.IsPromotion && Math.Abs(bestScore) < MATE_BOUND
                    && ((bound == Bound.BOUND_UPPER && bestScore < staticEval) || bound == Bound.BOUND_EXACT))
                {
                    updateCorrHist(ref corrHistEntry, bestScore, rawEval, depthLeft);
                }
            }

            return bestScore;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool shouldPrune(Board board, int depthLeft, int alpha, bool inCheck, int excludedMove, int prevPiece, int prevTo, bool pvNode, bool inSE, int eval, bool improving, int searchedCount, int sideToMove, int bestScore, int fpMargin, Move move)
        {
            if (move.RawValue == excludedMove)
            {
                return true;
            }

            if (!pvNode && !inCheck)
            {
                if (depthLeft <= FpMaxDepth && !move.IsCapture && !move.IsPromotion && searchedCount > 0 && Math.Abs(alpha) < MATE_BOUND && eval + fpMargin <= alpha)
                {
                    return true;
                }

                if (depthLeft <= LMPMaxDepth && !move.IsCapture && !move.IsPromotion && bestScore > -MATE_BOUND && searchedCount >= (LMPBase + (int)((long)depthLeft * depthLeft / ((long)ONE_PLY * ONE_PLY))) / (improving ? 1 : 2))
                {
                    return true;
                }

                if (depthLeft <= SEEPMaxDepth && searchedCount > 0)
                {
                    if (move.IsCapture && !see(board, move, Math.Min(0, -SEEPCaptureThreshold * depthLeft / ONE_PLY - captureHist[getCaptureHistIndex(sideToMove, move)] * SEEPCaptureHistMult / 32_768)))
                    {
                        return true;
                    }
                    if (!move.IsCapture)
                    {
                        int seepHist = quietHistory(board, move, sideToMove, prevPiece, prevTo);
                        if (!see(board, move, Math.Min(0, -SEEPThreshold * depthLeft / ONE_PLY - seepHist * SEEPHistMult / 32_768)))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        [SkipLocalsInit]
        private unsafe int qSearch(Board board, int ply, int alpha, int beta, bool inCheck)
        {
            if (enterNode(ply))
            {
                return 0;
            }

            ref int corrHistEntry = ref getCorrHistEntry(board);

            var prevPPE = ppStack[ply - 1];

            if (ply >= MAX_DEPTH - 1)
            {
                return nnue.evaluate(board) + corrHistEntry / CorrHistGrain;
            }

            bool pvNode = beta > alpha + 1;

            if (isDraw(board))
            {
                return 0;
            }

            TTEntry ttEntry = probeTT(board.ZobristKey, out bool hasEntry);
            int ttScore = hasEntry ? scoreFromTT(ttEntry.score, ply) : -INFINITY;

            if (!pvNode && hasEntry && isTTCutoff(ttEntry.bound, ttScore, alpha, beta))
            {
                return ttScore;
            }

            int eval = correctEval(getRawEval(board, inCheck, hasEntry, in ttEntry), corrHistEntry);

            if (!inCheck)
            {
                if (eval >= beta)
                {
                    return eval;
                }
                if (eval > alpha)
                {
                    alpha = eval;
                }
            }

            Move* mv = stackalloc Move[218];
            Span<Move> moves = new Span<Move>(mv, 218);
            board.GetLegalMovesNonAlloc(ref moves, !(inCheck && pvNode));
            int moveCount = moves.Length;

            if (moveCount == 0 && inCheck)
            {
                moves = new Span<Move>(mv, 218);
                board.GetLegalMovesNonAlloc(ref moves);
                moveCount = moves.Length;
            }


            if (moveCount == 0)
            {
                return inCheck ? -MATE + ply : eval;
            }

            int sideToMove = board.IsWhiteToMove ? 0 : 1;

            int* scores = stackalloc int[moveCount];
            scoreMoves(board, ply, mv, scores, moveCount, ttEntry.move, prevPPE.pieceMoved, prevPPE.targetSquare, sideToMove);

            int bestScore = inCheck ? -INFINITY : eval;

            for (int i = 0; i < moveCount; i++)
            {
                Move move = pickMove(mv, scores, i, moveCount);

                if (!inCheck && scores[i] < BAD_CAPTURE_CUTOFF)
                {
                    break;
                }

                makeMove(board, move, ply);
                bool givesCheck = board.IsInCheck();

                int score;
                if (i == 0)
                {
                    score = -qSearch(board, ply + 1, -beta, -alpha, givesCheck);
                }
                else
                {
                    score = -qSearch(board, ply + 1, -(alpha + 1), -alpha, givesCheck);
                    if (score > alpha && score < beta)
                    {
                        score = -qSearch(board, ply + 1, -beta, -alpha, givesCheck);
                    }
                }

                undoMove(board, move);

                if (stopSearch)
                    return 0;

                if (score >= beta)
                {
                    return score;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                }
                if (score > alpha)
                {
                    alpha = score;
                    updatePV(ply, move);
                }
            }

            return bestScore;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool enterNode(int ply)
        {
            pvLength[ply] = ply;
            if (stopSearch)
            {
                return true;
            }

            if ((++nodes & 2047) == 0 && (timer.MillisecondsElapsedThisTurn >= hardLimit || (nodeLimit != -1 && nodes > nodeLimit)))
            {
                stopSearch = true;
                return true;
            }

            if (ply + 1 > selDepth)
            {
                selDepth = ply + 1;
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool isDraw(Board board)
        {
            return board.IsFiftyMoveDraw() || board.IsRepeatedPosition() || board.IsInsufficientMaterial();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void makeMove(Board board, Move move, int ply)
        {
            board.MakeMove(move);
            prefetchTT(board.ZobristKey);
            nnue.makeMove(board, move, !board.IsWhiteToMove);

            ppStack[ply].pieceMoved = (byte)move.MovePieceType;
            ppStack[ply].targetSquare = (byte)move.TargetSquare.Index;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void undoMove(Board board, Move move)
        {
            nnue.undoMove();
            board.UndoMove(move);
        }

        const int LMR_DEPTH_SHIFT = 4;
        const int LMR_DEPTHS = (MAX_DEPTH * ONE_PLY) >> LMR_DEPTH_SHIFT, LMR_MOVES = 218;
        static readonly double[] lmrLnDepth = new double[LMR_DEPTHS];
        static readonly double[] lmrLnMoves = new double[LMR_MOVES];
        static readonly double[] capLmrLnDepth = new double[LMR_DEPTHS];
        static readonly double[] capLmrLnMoves = new double[LMR_MOVES];
        static double lmrBase, lmrScale;
        static double capLmrBase, capLmrScale;
        static int lmrBuiltBase = int.MinValue, lmrBuiltMult = int.MinValue;
        static int capLmrBuiltBase = int.MinValue, capLmrBuiltMult = int.MinValue;

        static void ensureLmrTable()
        {
            if (lmrBuiltBase != LmrBase || lmrBuiltMult != LmrMult)
            {
                for (int d = 1; d < LMR_DEPTHS; d++)
                {
                    lmrLnDepth[d] = Math.Log(d / (double)(ONE_PLY >> LMR_DEPTH_SHIFT));
                }
                for (int m = 1; m < LMR_MOVES; m++)
                {
                    lmrLnMoves[m] = Math.Log(m);
                }

                lmrBase = ONE_PLY * (LmrBase / 100.0);
                lmrScale = ONE_PLY * LmrMult / 1024.0;

                lmrBuiltBase = LmrBase;
                lmrBuiltMult = LmrMult;
            }

            if (capLmrBuiltBase != CapLmrBase || capLmrBuiltMult != CapLmrMult)
            {
                for (int d = 1; d < LMR_DEPTHS; d++)
                {
                    capLmrLnDepth[d] = Math.Log(d / (double)(ONE_PLY >> LMR_DEPTH_SHIFT));
                }
                for (int m = 1; m < LMR_MOVES; m++)
                {
                    capLmrLnMoves[m] = Math.Log(m);
                }

                capLmrBase = ONE_PLY * (CapLmrBase / 100.0);
                capLmrScale = ONE_PLY * CapLmrMult / 1024.0;

                capLmrBuiltBase = CapLmrBase;
                capLmrBuiltMult = CapLmrMult;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int lmrReduction(int depthLeft, int moves)
        {
            int d = depthLeft >> LMR_DEPTH_SHIFT;
            double lnDepth = d < LMR_DEPTHS ? lmrLnDepth[d] : Math.Log(depthLeft / (double)ONE_PLY);
            double lnMoves = moves < LMR_MOVES ? lmrLnMoves[moves] : Math.Log(moves);

            return (int)(lmrBase + lnDepth * lnMoves * lmrScale);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int lmrCapReduction(int depthLeft, int moves)
        {
            int d = depthLeft >> LMR_DEPTH_SHIFT;
            double lnDepth = d < LMR_DEPTHS ? capLmrLnDepth[d] : Math.Log(depthLeft / (double)ONE_PLY);
            double lnMoves = moves < LMR_MOVES ? capLmrLnMoves[moves] : Math.Log(moves);

            return (int)(capLmrBase + lnDepth * lnMoves * capLmrScale);
        }
    }
}
