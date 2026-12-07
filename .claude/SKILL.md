---
name: explain
description: Explain something from this project in short, simple English — a benchmark result, an architecture decision, a finding, or a trade-off. Use when the user asks "why", "what does this mean", "explain", or says a previous answer was too long.
---

# Explain — short answers only

The user's first language is Thai. Long English answers are hard to use. Be short.

## Rules

1. **Answer in the first sentence.** No warm-up, no restating the question.
2. **Max ~200 words.** If it needs more, it needs a table instead.
3. **Tables and bullets, not paragraphs.**
4. **Short sentences. Simple words.** Say "slow", not "suboptimal latency profile".
5. **Numbers, not adjectives.** "10.8s vs 0.58s" beats "much slower".
6. **End with one line: what to do next.**
7. **No hedging paragraphs.** State the caveat in one clause, then stop.

## Shape to follow

```
<one-sentence answer>

| thing | number | meaning |
|---|---|---|

**Why:** <1-2 sentences>

**Next:** <one line>
```

## For this project specifically

- **Benchmark results** → give the number, what it means, and the decision it drives. Not the methodology.
- **Architecture choices** → say what was chosen, what was rejected, and the one measurement that decided it.
- **Trade-offs** → two options, one table, one recommendation. Never a list of five.
- **Bad news** → say it plainly in one sentence, then the workaround.

Facts stay accurate. Cut the words, never the numbers, the caveats that change a decision, or an admission that something was wrong.
