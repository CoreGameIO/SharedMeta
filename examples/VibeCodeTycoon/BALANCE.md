# Balance: four strategies, one finish line

A race can be run in four ways. They should take about the same time in equally good hands, and still be four
different games. This page is the math behind that and the numbers it gives.

| Strategy | Gains | Pays with |
|---|---|---|
| **Solo Viber** | Flow: a ticket goes 50% faster and with 10% less risk while the person stays at it. Models at half price, a better one from the start, +75 tokens a minute, up to three computers, nobody to hire, no meetings | One person: 2 s to run to another computer, and leaving breaks the flow. One fatigue for all the work, 125% tokens per ticket, tickets pay 90% |
| **Full Squad** | 80% tokens, few hallucinations, tires slowly (65%), cheap desks | Each extra desk slows all of them by 14% (meetings), models cost 120%, tickets pay 90% |
| **Balanced Studio** | Extra tokens at the start, no weak side; meetings cost 8% per extra desk | No strong side either |
| **Garage Blitz** | Two desks at once, desks at 70% of the price, more tokens per minute | 120% tokens, more hallucinations and debt, tires faster (120%) |

The numbers are in `approaches` and `balance` of `VibeCodeTycoon.Shared/Content/content.json`.

## The model

`VibeCodeTycoon.Tests/BalanceModel.cs` computes a race without dice, from expected values.

**One desk.** It repeats a cycle: the ticket, the clicks of the player, its share of the rest. In solo it also
waits for the run to it. One computer is in flow; the others work on their own, slower and with the higher risk.

```
cycle    = ticket time + clicks × reaction + rest per ticket
features = expected features of the ticket / cycle        (cash, tokens and debt likewise)
```

The expected features of a ticket take the hallucination risk `p` into account: `F × (1 − p)`, plus `F × p × y` for
the share `y` that the player ships anyway. Debt is paid off as it comes, so it counts as a cost.

**Fatigue.** Work adds 28 points a minute, times the strategy's percentage. Above 50, each point adds 4% to the
chance of a burnout after a ticket. A burnout takes 50 s, a break 10 s, and both reset fatigue to zero, so the work
between two resets is a renewal cycle. Only two expectations matter:

```
alive(1) = 1,   alive(k+1) = alive(k) × (1 − burnout(k))
tickets per round = Σ alive(k)
rest per round    = Σ alive(k) × burnout(k) × 50 s  +  alive(last) × 10 s
```

**The studio.** Between two purchases all rates are constant, so the time to the next event is a division: cash for
the next purchase, features for the next goal, or the end of the token stock. With the stock empty, everything runs
at the speed tokens regenerate. The race is the sum of these steps.

## Does it agree with real races?

Simulated players run the real `StudioService` with its dice, 100 races for each row. Time is minutes:seconds; the
page shows a minute as an hour of studio work.

| Player | Strategy | Model | Races | Time | Tokens |
|---|---|---|---|---|---|
| expert | solo | 6:28 | 6:56 | −7% | −8% |
| expert | team | 6:02 | 6:34 | −8% | −6% |
| expert | balanced | 6:17 | 6:44 | −7% | −7% |
| expert | blitz | 6:06 | 6:59 | −13% | −8% |
| good | solo | 7:35 | 8:29 | −11% | −18% |
| good | team | 9:02 | 8:40 | +4% | −8% |
| good | balanced | 8:35 | 8:20 | +3% | −10% |
| good | blitz | 7:56 | 8:25 | −6% | −5% |
| average | solo | 9:13 | 10:34 | −13% | −20% |
| average | team | 10:11 | 10:06 | +1% | −6% |
| average | balanced | 9:52 | 9:50 | 0% | −9% |
| average | blitz | 8:49 | 9:36 | −8% | −5% |

The model is mostly optimistic: it knows no half-finished tickets at the end and no money that waits for a click.
There is no model for the players without a plan of purchases. Tokens of solo are its weakest guess: it does not
know which tickets the player leaves halfway.

It also finds the same best moment for a break as the races do (expert, model / races):

| Break at fatigue | 30 | 40 | 50 | 60 | 70 | never |
|---|---|---|---|---|---|---|
| solo | 6:42 / 7:02 | 6:32 / 6:47 | 6:47 / 7:04 | 7:35 / 7:44 | 8:21 / 8:17 | 8:26 / 8:20 |
| team | 6:12 / 6:48 | 6:05 / 6:42 | 6:04 / 6:37 | 6:28 / 6:45 | 6:49 / 6:49 | 6:50 / 6:50 |
| balanced | 6:27 / 6:50 | 6:19 / 6:46 | 6:24 / 6:47 | 6:54 / 6:57 | 7:18 / 7:01 | 7:21 / 7:02 |
| blitz | 6:15 / 7:02 | 6:09 / 6:58 | 6:22 / 6:59 | 6:46 / 7:21 | 7:18 / 7:37 | 7:22 / 7:37 |

A team hardly needs breaks. One person who does everything does.

## Are the strategies equal?

| Player | Solo | Team | Balanced | Blitz | Slowest / fastest |
|---|---|---|---|---|---|
| expert | 6:56 | 6:34 | 6:44 | 6:59 | 1.06 |
| good | 8:29 | 8:40 | 8:20 | 8:25 | 1.04 |
| average | 10:34 | 10:06 | 9:50 | 9:36 | 1.10 |
| newcomer | 11:18 | 11:42 | 11:39 | 10:43 | 1.09 |
| listener | 18:13 | 18:38 | 18:30 | 17:26 | 1.07 |
| first-timer | 21:53 | 27:46 | 28:17 | 25:59 | 1.29 |

The last two are explained below. Solo is the kindest to a first-timer.

Equal in time, different in everything else (a good player):

| | Solo | Team | Balanced | Blitz |
|---|---|---|---|---|
| Tokens for the product | 2881 | 1742 | 2101 | 2616 |
| First milestone (MVP) | 3:13 | 3:48 | 3:29 | 3:07 |
| Burnouts in a race | 1.0 | 0.6 | 0.6 | 2.1 |
| First strong model (tier 4 or higher) | 0:57 | 5:20 | 4:35 | 5:19 |
| Big tickets done | 24.0 | 17.5 | 18.3 | 21.8 |
| Big tickets merged clean | 88% | 96% | 94% | 82% |

**Solo is for big tickets.** It has a strong model minutes before anybody else, and flow makes a long ticket pay.
It can be played in two ways that end at the same time in an expert's hands: one strong computer that is hardly ever
left, or three with a run between them.

This is why the leaderboard has two orders: by hours the strategies compete with each other, by tokens the team is
hard to beat, and the filter by strategy compares like with like.

## Is it a challenge?

First places against the three rivals, % of races (solo / team / balanced / blitz):

| Player | League 1 | League 2 | League 3 | League 4 |
|---|---|---|---|---|
| expert | 100 / 100 / 100 / 100 | 100 / 100 / 100 / 100 | 99 / 100 / 100 / 95 | 18 / 42 / 34 / 13 |
| good | 100 / 100 / 100 / 100 | 100 / 100 / 100 / 100 | 41 / 8 / 38 / 31 | 1 / 0 / 0 / 0 |
| average | 100 / 100 / 100 / 100 | 100 / 100 / 100 / 100 | 0 / 0 / 0 / 1 | 0 / 0 / 0 / 0 |
| newcomer | 100 / 100 / 100 / 100 | 100 / 100 / 100 / 100 | 0 / 0 / 0 / 0 | 0 / 0 / 0 / 0 |
| listener | 98 / 95 / 93 / 98 | 41 / 32 / 32 / 59 | 0 / 0 / 0 / 0 | 0 / 0 / 0 / 0 |
| first-timer | 52 / 13 / 6 / 25 | 9 / 0 / 1 / 6 | 0 / 0 / 0 / 0 | 0 / 0 / 0 / 0 |

Bots are not people, and the first balance was wrong for that reason: its "newcomer" clicked every three seconds,
and the first real player came last in league 1 with 26 features of 80. So two bots were added. The **first-timer**
copies that race: slow clicks, tickets above the model, money that lies for a minute, no breaks. The **listener** is
the same player who follows the adviser every other time. Leagues 1 and 2 are set for these two. Listening nearly
always wins the first, and not caring usually loses it. The second takes a listener two or three tries, and sends
them back only after 3–14% of the races. The big step is now league 3: its rivals release in about 9 minutes, against
19–20 in league 2, so it needs fast clicks and a plan. One real race is a small sample, so expect to tune this again.

## Changing the balance

`StrategyTests` holds the limits: strategies within 12% of each other (25% for a newcomer and a listener, 35% for a
first-timer), the model within −20…+8% of the races, the best break between 30 and 50, a strong model and big tickets
for solo, a range of first places for each league. Change `content.json`, then print the tables again:

```bash
dotnet test examples/VibeCodeTycoon/VibeCodeTycoon.Tests -c Release --filter StrategyTests --logger "console;verbosity=detailed"
```
