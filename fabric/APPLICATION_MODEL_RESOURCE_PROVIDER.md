# Application Model v2: the ResourceManager, fabric, and composite resources

> **Status:** v2 working design, 2026-11-18. It replaces v1 (2026-11-17), which is kept at
> [archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v1.md](archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v1.md). It was
> design only until 2026-11-24, when you approved it and the build began: the paragraph of this block that begins
> "Approved 2026-11-24" has it. You had approved v2 as the direction on 2026-11-22: the paragraph below that begins
> "Revised 2026-11-22 a second time" has it. That releases the removal inventory. Two things in it waited for row 9
> of §15, which you decided on 2026-11-23, and they wait no longer (§12.2).
>
> **Revised 2026-11-18, after your choice of shape:** the AppHost surface is **sections**. An AppHost declares each
> resource in one statement, `app.<Provider>.Add("name", new() { ... })`, the shape you chose on 2026-11-18 over the
> panel's recommendation. Every area's resource type now predefines its workload, and a resource is physical or
> virtual. Changed: §0, §1, §4.3, the introduction of §7, §7.1, §7.3, §7.4, §7.6, §7.8, the new §7.10, the AppHost
> snippets and the prose that names AppHost members in §2, §3, §8 and §10, then §11, §12 to §15 and the Appendix. A
> paragraph or less was added in §4.1, §4.2, §5.1, §6.1, §7.2, §7.5 and §9.10. The callback builder surface of
> earlier the same day is superseded and is kept only as evidence in §11.4. The document as it stood before this
> revision is at
> [archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-builder-surface.md](archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-builder-surface.md),
> and the BookStore example on the builder surface is `archive/bookstore-v2.builder-surface.tar.gz`. The example on
> sections is in [bookstore-v2/domains/](bookstore-v2/domains/README.md).
>
> **Revised 2026-11-19, after your rule for deploys and the API:** you decided four things. The ResourceManager serves
> every resource's API on its one listener, and a provider ships types and actions, never a web service. A deploy
> overrides what was done through a PATCH and never fails because of one. A deploy makes each resource its document
> declares exactly what the document says: a field the document leaves out goes back to its default, and between
> deploys a PATCH holds. The price: a routine deploy undoes an emergency change made through the API or a UI, a
> setting the code never mentions included, and the server does not refuse it (§0, point 13). Where a PATCH grew a
> volume, which cannot shrink, the deploy passes, keeps the applied size and flags the difference until the code says
> the same (decision 37). That the same holds for every field that cannot move back is my reading and is
> **[proposed]**. The per-field owners of the earlier draft are gone, which is my consequence of the second of those
> four and not your wording. Changed: §1, §4.2, §5.2, §5.3, §6.1, §7.1, §7.5, §7.10, §8.2, §8.8, §8.11, §9.6, §9.7,
> §10.5, §10.6, §11.1, §11.3, §14 and §15, and the example's README and pipeline. A paragraph or less was added or
> changed in the table under "How to read this", §0, §2, §3, §5.4, §5.5, §6.2, §7.3, §7.4, §7.6, §8.13, §9.5, §10.4,
> §10.7, §11.2, §11.4, §12.4 and the Appendix. Four sentences about decision 17 (§1, §7.1, §7.10, §15) now say what
> row 17 says: you answered it on 2026-11-19. Everything else that goes beyond those four things was my proposal and
> was marked **[proposed]** on that day. The next paragraph says what you have accepted of it since. The document as
> it stood before this revision is in
> [the archive](archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-before-deploy-rule.md).
>
> **Revised 2026-11-21, after your decisions on roles:** you decided three things, and a fourth that evening. On
> 2026-11-20 a decision card asked who defines roles, and you chose "New roles under new names": nobody redefines a
> predefined role, and a team writes a named role in its AppHost, based on a predefined one. On 2026-11-21 you
> answered my five questions about that design with "I'll go with all the recommendations you suggested". I read that
> as the five answers, the four smaller defaults under them and the design they belong to, and §1 states that reading
> once: Operator itself changes operable settings; a resource's declaration may mark its own settings as operable; a
> custom role follows its base at an RM upgrade; `escalate` and `delegate` hand out a right their holder does not
> hold; and an assignment names a custom role only from the origin that defined it. The same day a second card asked
> "Count decisions 29, 35 and 38 as accepted too, as the roles rest on them?", and you chose "Yes: 29, 35 and 38": §15
> records them as decided as written, the Operator role, the hold with pause and resume, and what a PATCH may change.
> The price: every existing assignment of Operator gains a write at the upgrade, and a deploy of one application that
> lists a new operable key widens what everyone who holds Operator on that resource may change, whoever gave them the
> role. A custom role changes at an RM upgrade without its author acting, and on-call gains nothing on a type until
> its provider has listed its keys, its parts and its actions, which no provider has (§0, points 14 to 21). Changed:
> §0, §1, §5.2, §5.3, §6.1, §7.1, §7.5, §8.11, §10.5, §10.6, §10.7, §11.1, §11.2, §11.4, §14 and §15, and the orders
> AppHost of the surface and of the example, with the example's access file. A paragraph or less was added or changed
> in the table under "How to read this", §3, §4.2, §6.2, §7.3, §7.4, §7.8, §7.10, §8.2, §8.5, §8.8, §9.6, §9.7, §9.9,
> §10.4, §11.3, §12.3, §12.4, §13 and the Appendix. Of the decisions this revision touches, three stay **[proposed]**
> in whole or in part: 39, 45, which holds the fine print of the roles design and every name I made up for it, and 36
> but for its first sentence. The second card left 36 and 39 out. That evening a third card asked "Accept that the
> ResourceManager keeps each application's last deployed document?", and you answered "Yes keep one document." in a
> message. Five of the decisions above read that document (§0, point 22). The rest of decision 36 stays **[proposed]**
> (§1). The next paragraph says what you decided of it on 2026-11-22. A **[proposed]** mark that still stands beside
> decision 29, 35 or 38 is on a sentence that says more than the row does. `ROLES_PROPOSAL.md`, beside this document,
> holds the comparison with the designs you did not choose. The document as it stood before this revision is in
> [the archive](archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-before-roles.md).
>
> **Revised 2026-11-22, after your answer on what the RM tells whoever changes a resource through the API:** a
> decision card asked "Tell whoever changes a resource through the API that a deploy will undo it?", and you chose
> "Tell them nothing". The answer to a PATCH says nothing about a later deploy undoing it, nothing lists such a
> change, and `cohesion deploy` has no gate for pipelines. The price: on-call learns that a pull request was needed
> only when the change is gone, and a deployer sees a line in `what-if` that the pull request did not write, with
> nothing that says where it came from (§0, point 13). What follows from your answer for `what-if`, for the operation
> of a PATCH and for decision 39 is my consequence and not in your words, and what `what-if` prints stays
> **[proposed]** (§1). Changed: §0, §1, §4.2, §5.2, §5.3, §6.1, §7.5, §9.7, §11.1, §14 and §15, and the example's
> README and pipeline. A paragraph or less was added or changed in the table under "How to read this", §5.4, §6.2,
> §7.6, §7.10, §8.8, §8.11, §9.5, §9.6, §10.5, §10.6, §11.3 and the Appendix. The document as it stood before this
> revision is in [the archive](archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-before-silent-undo.md).
>
> **Revised 2026-11-22 a second time, after your answers on IdentityHub's database:** you decided two things. A
> decision card asked "Approve v2 now, with your database package replacing the hidden store?", and you chose
> "Approve seven, rewrite the store part": rows 1 to 7 of "Before sign-off" in §15 are decided, and rows 8 and 9,
> the two about the store, came back to me. Your message of the same day had turned the store around: "What I expect
> now is a database package to be built for the IdentityHub store", with a data layer that is "swappable via a
> IIdentityHubStore interface". You then asked "Could we not use both a hidden mechanism and the design I
> proposed?". A second card asked "Use both a hidden database and your declared database package for IdentityHub?",
> and you chose "Both, hidden by default". A hub whose declaration names no database gets a private one, which is
> what §8 called the store tier, now built from the hub's database package. A hub whose declaration names a database
> runs on that database: the application declares it like any other database, and its program calls the same
> package. The price, in the card's words: "Upgrade, backup and restore are tested on two paths." Six more costs
> were mine to state, and the rule behind each was **[proposed]** in this revision. Three of them you decided later
> that day, and the rule behind a fourth on 2026-11-23, as each says. A hub keeps the form it had at its first
> deploy: nothing moves it between the two in the first version, also while it holds no user yet; on 2026-11-22 you
> decided that lock (the third paragraph below). With a declared database, the program that holds identity's data is
> one your developer wrote, by my reading of your sketch, which you confirmed later that day (the next paragraph).
> The database and the hub are two programs that must be deployed in order; on 2026-11-23 you decided the rule that
> orders them inside one application (the eighth paragraph below). The RM offers no restore and no schema approval
> for that database, because this document names neither for the Database type; on 2026-11-22 you decided that the
> first version ships so (the second paragraph below). Whoever may operate or delete databases at that scope reaches
> it, and every reader of its one connection secret can read and write identity's data. And its durability and its
> buffer pool are in no AppHost (§0, point 23). What your two answers decided, sentence by sentence, is in §1. Every
> name, spelling, error code and rule that this revision adds is my consequence and not in your words, and is marked
> **[proposed]**: decision 46, IdentityHub's database in both forms, but for what the second card said, for what the
> third, the fourth and the fifth card decided later that day (the next three paragraphs), and for who supplies the
> database's name, which a tenth card decided on 2026-11-23 (the tenth paragraph below); decision 47, on the order
> in which the RM brings resources up, which this revision wrote as "after the resources it references" and which
> you decided on 2026-11-23 in a ninth card's words, "what it reads" (the eighth paragraph below); and rows 8 and 9
> in their smaller form, which say where the private database's settings are written and who builds its program; row
> 8 you decided later that day (the fourth paragraph below), and row 9 on 2026-11-23, in two answers: who builds its
> program (the fifth paragraph below) and which host that program is built on (the sixth). Three readings of mine
> under decision 46 needed a plain yes or no from you before the rest: who writes the program of a declared
> database, when a hub's form is fixed, and what stands in for a restore of a declared database. You answered all
> three later that day (the next three paragraphs). Changed: §0, §1, §6.2, §8, §11.4, §12, §13, §14 and §15, and the
> identity AppHost of the surface and of the example, with the example's new database project. A paragraph or less
> was added or changed in "How to read this", §4.2, §5.1, §6.1, §7.1, §7.3, §9, §10.5, §10.6 and the Appendix. Every
> diagram and example outside §8 still shows a hub on its private database, and "How to read this" says so once. In
> §4.2 the change is one name: the envelope's example wrote the database's output as `connectionString`, where every
> other place says `connectionSecret`. The document as it stood before this revision is in [the
> archive](archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-before-database-package.md).
>
> **Recorded 2026-11-22, later the same day, your answer on who writes the database project:** a third card asked
> "Have your developer write the IdentityHub database project, or have Cohesion ship it?", and you chose "Developer
> writes it". The card said of that answer: "Each application has a Database project whose one line calls the hub's
> package, as BookStore now shows, so a program your developer wrote holds identity's data." So the first of my
> three readings under decision 46 is decided: where an application declares a database for its hub, the developer
> writes that database's project. Two readings still needed your yes or no after that: when a hub's form is fixed,
> and what stands in for a restore of a declared database. The next paragraph has your answer on the restore, and
> the one after it your answer on the form. The answer on who writes the project decides no name and no spelling,
> and it does not decide that BookStore takes the declared form: those stay **[proposed]**, but for one part of the
> spelling that you decided on 2026-11-23: the line passes no database name (the ninth paragraph below). Changed:
> this block, "How to read this", §0, §1, §8.1, §8.2, §8.3, §8.6, §8.9, §8.13 and §15, each by a sentence, a row or
> one short block, and four passages of the example's README and one sentence of the surface's SURFACE.md. No
> archive copy was made for this record.
>
> **Recorded 2026-11-22, later still, your answer on a declared database without a restore:** a fourth card asked
> "Ship a hub on a declared database before the ResourceManager can restore that database?", and you chose "Yes,
> ship without it". The card said of that answer: "The declared form ships in the first version; a restore there is
> an export and import by hand, and a destructive schema change is approved in the database program." So the third
> of my three readings under decision 46 is decided. One reading still needed your yes or no after that: when a
> hub's form is fixed. The next paragraph has your answer. The answer decides no name and no error code, and not
> that the hub's three store actions are refused on such a hub: that rule stays **[proposed]**. It does not decide
> whether the Database type gets a restore and a schema approval of its own later, or who would hold them: that
> stays an open question of §15. Changed: this block, "How to read this", §0, §1, §8.1, §8.2, §8.11, §8.13, §13, §14
> and §15, each by a sentence, a row or one short block, and five passages of the example's README and two sentences
> of the surface's SURFACE.md. No archive copy was made for this record either.
>
> **Recorded 2026-11-22, after that, your answer on when a hub's form is fixed:** a fifth card asked "Lock a hub's
> choice of database at its first deploy?", and you chose "Yes, locked at first deploy". The card said of that
> answer: "Once deployed, a hub cannot switch between the hidden and a declared database, even while empty or on a
> developer's machine. To switch, you delete the hub and deploy it again." So the second of my three readings under
> decision 46 is decided, and none of the three is open. The answer decides no name and no error code,
> `PlacementImmutable` included. It does not decide the moment inside the first deploy from which the lock holds,
> and not that a hub on a declared database may not name another one: both stay **[proposed]**. What a delete does
> to the hub's data, and what stands in the way of deleting a hub that other applications read, are my consequences
> (§8.13, point 6), and §15 has three new questions about that step. Whether a later version gets a move between the
> two forms stays an open question of §15. Changed: this block, "How to read this", §0, §1, §6.1, §8.1, §8.2, §8.11,
> §8.13, §11.4, §14 and §15, each by a sentence, a row or one short block, and five passages of the example's
> README, one comment of its identity AppHost and six passages of the surface's SURFACE.md. No archive copy was made
> for this record either.
>
> **Recorded 2026-11-22, last of that day, your answer on where the private database's settings are written:** a
> sixth card asked "Set the hidden database's settings in the AppHost or in Program.cs?", and you chose "In the
> AppHost, on the hub". The card said of that answer: "Durability, memory, size and disk of the hidden database are
> written in the hub's Store block in the AppHost. A release of the hub's program never restarts the process that
> holds the data." So row 8 of §15 is decided in its smaller form, for the private database: its durability, its
> memory, its size and its disk are written in the `Store` block of the hub's declaration in the AppHost, and not in
> Program.cs. That "memory" is the buffer pool, "size" the tier's size and "disk" its storage is my reading (§1).
> The card's second sentence was too broad, and that is my mistake and not a decision of yours: it holds only in the
> `dedicated` placement, where the private database has a process of its own, and there only for a release that
> changes nothing but the hub's own code. A release that raises the Cohesion version or changes a setting of the
> store restarts that process too (§8.8). In the `embedded` placement the database runs inside the hub's web
> process, so every release of the hub restarts it, wherever its settings are written (§8.6). The answer decides no
> spelling of a member and no name, and it names four settings: that the backup policy and the store's hatch are
> written in the same block is mine. It does not decide who builds the private database's program, which is row 9
> and which you decided the next day (the next paragraph), and not where the durability and the buffer pool of a
> declared database are written, which stays an open question of §15. Changed: this block, "How to read this", §0,
> §1, §8.1, §8.6, §8.8, §8.9, §8.13, §15 and the Appendix, each by a sentence, a row or one short block, and two
> passages of the example's README and one of the surface's SURFACE.md. No archive copy was made for this record
> either.
>
> **Recorded 2026-11-23, your answer on who builds the private database's program:** a seventh card asked "Choose
> who builds the hidden database's program when it runs on its own", and you chose "SDK builds it at publish". The
> card said of that answer: "Publishing a hub also builds a small program and a second image for its hidden
> database, with no application code in it. Cost: new SDK build machinery and a rewritten rule on generated entry
> points." So row 9 of §15 is decided in its smaller form: the SDK builds the program and the image that a hub's
> private database runs where it has a process of its own, and it builds them when the developer publishes the hub,
> with no application code in them. A publish does not know the placement, so they are built also where the database
> is then embedded. You accepted two costs with the answer: new SDK build machinery, and a rewritten rule, which is
> the sentence of `resource-areas.md` on generated entry points. So that line and the two tier items of
> `build-system.md` no longer wait for row 9 (§12.2). The answer decides no name of the SDK's items, targets or
> files, and not the wording of the rewritten rule. One part of row 9 it left open: which host that program is built
> on, the hub's own or the Database area's. You decided that part later the same day (the next paragraph). It does
> not decide either whether a later version has Cohesion publish one stock image. The answer also showed a gap that
> is mine: the hub's project does not see its AppHost, so as §8.9 is written a hub that names a database still
> builds the second image when it is published, and nothing uses it. The AppHost's own `deploy` runs that publish
> and could leave the tier out, which is not designed. §8.9 said otherwise until this record, and §15 now asks. And
> reading the Database host's code for the part of row 9 that was still open then, I found two costs overstated that
> this document gave for that host. What it called that host's administration endpoint is an HTTP health listener,
> created only where the program calls for one or where a platform that names a gateway assigns an `http` endpoint,
> and the store tier has a readiness port on either host. And what that host adds to the IdentityHub framework is
> two assemblies. So the two hosts are closer than this document said. I still recommended the hub's own, for a
> third reason that §8.4 now gives: the embedded placement keeps the small service on either host (§8.4; §8.9, the
> table's row on the Database area's host). Changed: this block, "How to read this", §1, §8.1, §8.4, §8.8, §8.9,
> §8.11, §8.13, §12.2, §15 and the last paragraph of the Appendix, each by a sentence, a row or one short block; in
> the example two passages of its README and one comment each in the hub's project file, in `Directory.Build.props`
> and in the pipeline; and one passage of the surface's SURFACE.md. No archive copy was made for this record either.
>
> **Recorded 2026-11-23, later the same day, your answer on which host that program is built on:** an eighth card
> asked "Choose which host the hidden database's own process runs on". You did not tap it. You asked me to explain
> its first option, "IdentityHub's own small host", and after my two answers you wrote: "Oh I understand now. In
> that case let's go with Option A." The card said of that option: "The same small service runs inside the hub or on
> its own; on its own it adds a TLS listener, a credential check and a health port. Cost: a second host, with its
> own readiness check and backup." So the second question of row 9 of §15 is decided, and with it the row whole:
> where a hub's private database runs in a process of its own, the program the SDK builds runs a small host of
> IdentityHub's own, and not the Database area's host that a declared database runs on. All nine rows of "Before
> sign-off" in §15 are now decided. You chose after my two answers had shown you that program as one call into an
> entry of `IdentityHub.Hosting`, so I count that shape as chosen with the option (§1 has the sentences). The answer
> decides no name: I said so in both answers, and every name of §8.4 and §8.9 stays **[proposed]**. Nor does it
> decide how the credential is checked: the card said "a credential check", and that the check is a shared secret is
> mine. It does not reach the open question of §15 on a publish that builds an image nothing deploys. Changed: this
> block, "How to read this", §1, §8.1, §8.4, §8.9, §8.13, §15 and the last paragraph of the Appendix, each by a few
> sentences, a few rows or one short block; in the example two passages of its README and one comment in the hub's
> project file; and one passage of the surface's SURFACE.md. No archive copy was made for this record either.
>
> **Added 2026-11-23, after that record and ahead of the card on decision 47:** §6.2 now names two other rules that
> the order of resources could follow, that the developer writes each wait and that nothing waits between declared
> resources, with what each gains and costs. It compares the three rules with Aspire, Kubernetes and Bicep. It also
> said two things about the rule as it was then proposed, in the words "every resource it references", that were not
> written before: a resource cannot wait for one that it reads nothing from, and read by those words the rule made a
> network policy wait for the program it names. Row 47 of §15 points there, and the open questions of §15 ask about
> both. Nothing is decided by this addition, and neither of the two other rules is designed. The card was posted
> after it, and you answered it later that day (the next paragraph). No archive copy was made.
>
> **Recorded 2026-11-23, later the same day, your answer on the order in which the RM brings resources up:** a ninth
> card asked "Choose how the RM orders a program and the database it reads", and you chose "References set the
> order": "In one application the RM creates or updates a resource once what it reads is Ready. Across applications
> your pipeline orders them. Cost: while a resource is not Ready, no change reaches its readers." So decision 47 is
> decided in the card's words (row 47 of §15). Inside one application the RM creates or updates a resource only once
> what it reads is Ready, at a first deploy and at every later one. Across applications the RM orders nothing, and
> the pipeline orders the deploys. And no developer writes a wait for what a resource reads. You did not choose "The
> developer writes each wait" or "No wait between resources". The card's sentence said "what it reads", where this
> document had said "every resource it references". I chose the narrower words on purpose, which the card did not
> tell you. After your tap I told you only that it does not settle whether a network policy waits for the program it
> names. So I count one case as not decided in either direction: a reference that only names the resource it acts
> on, such as a network policy's reference to the program it limits. Nor is an exemption decided for a read that a
> program can run without, which the card's words do not give. Mine and **[proposed]** stay the condition
> `DependenciesReady` and its reasons, the refusal of a cycle, and that a parameter or a secret of the environment
> delays nothing. The card's reason ended: "Not designed: how long a wait lasts, how it ends, and a wait where
> nothing is read." Those three stay not designed. Changed: this block, "How to read this", §0 point 23, §1, §6.2,
> §8.1, §8.8, §8.10, §8.13, §11.4, §13, §14, §15 and the last paragraph of the Appendix. Most of them change by a
> few sentences. In §6.2 the bullet on the order is rewritten whole with its sub-bullets, §1 gains a block with a
> table, and in §15 row 47, its bullet and the open questions on the order are rewritten. In the example six
> passages of its README changed. No archive copy was made for this record either.
>
> **Added 2026-11-23, after that record and ahead of a card on who supplies the database's name:** §8.3 then said
> three things about the one line of a declared database's program that were not written before. Main has a form
> that names a database from its schema, so a name that the developer does not type has a precedent. An engine
> refuses a second database of a name it already declares, so in either spelling of the line the databases of two
> hubs share one engine only once a hub can be told its database's name. And as written the line opens no SQL port:
> on main an engine has a server only where its builder adds one, and no host adds it. A server with nothing set is
> refused outside a managed program, and inside one it takes the platform's `sql` endpoint over plain TCP and admits
> every connection. None of BookStore's three Database programs adds a server. The card of 2026-11-22 on who writes
> that project said "whose one line calls the hub's package, as BookStore now shows". I had not seen the gap then,
> and the card did not tell you of it. By my reading your answer stands either way: it decided who writes the
> project, and not how many lines its program has. §15 gained an open question on who opens that port, and its
> question on the database's name then listed three answers, the third of them new, and the wider case. §8.7, §8.8
> and §13 each gained a sentence or two that point at the gap. In the example four passages of its README and one
> comment in each of its three Database programs said what is said here of the port. Nothing was decided by this
> addition, and nothing in it is designed. The card was posted after it, and you answered it later that day (the
> next paragraph). No archive copy was made.
>
> **Recorded 2026-11-23, later the same day, your answer on who supplies the database's name:** a tenth card asked
> "Choose who supplies the IdentityHub database's name inside the database engine", and you chose "The hub's package
> supplies it": "The developer's line passes no database name, as in your sketch. The engine's name is not part of
> this choice. The hub connects to the name its package fixes. Cost: the program does not show it." So one more part
> of decision 46 is decided in the card's words (row 46 of §15). The one line of a declared database's program
> passes no database name, the hub's package fixes that name, and the hub connects to it. You did not choose "The
> developer's line states it", which is how this document wrote the line until then. The answer decides no value and
> no other name. That the name is `identity`, the extension's name `AddIdentityHubDatabase` and the engine's name
> `main` stay mine and **[proposed]**, and of the engine's name the card said that it "is not part of this choice".
> That the hub's own callers of the extension pass no name either is my consequence, and so is where the package
> keeps the name. The card's reason ended: "Not designed in either: telling a hub another name, as two hubs'
> databases in one engine would need." That stays not designed, and so does who opens the SQL port of that program,
> which the card did not ask. After your tap I told you that the name's value is still only my proposal. Changed:
> this block, "How to read this", §0 point 23, §1, §8.1, §8.2, §8.3, §8.4, §8.5, §8.6, §8.7, §8.9, §8.10, §8.13,
> §12.1, §15 and the last paragraph of the Appendix, most of them by a sentence, a row or the spelling of one line.
> §1 gains a block with a table, in §8.3 the bullet on the names is rewritten, §8.13 gains a point, and in §15 the
> open question on the database's name is rewritten. In the example four passages of its README and the program of
> `identity-db` changed, and three passages of the surface's SURFACE.md. No archive copy was made for this record
> either.
>
> **Added 2026-11-23, after that record and ahead of a card on who opens the SQL port:** a checker of that card's
> draft read the Database area on main once more, and §8.3 and §15 now say five things that were not written. A
> Database program with no server would report itself healthy on main while nothing can connect to it. The call that
> main's two templates make binds the program's own configured address, by default on loopback, and is not the call
> a managed program needs. The server call is where a developer sets the authenticator and the limits today, so a
> server that Cohesion adds by default needs another place for them. Two things can be done on main as it stands:
> the SQL package can add a server where the program added none, and the host can refuse a managed program whose
> engine has none. That second one is a fourth answer to the question, and §15 names it. Nothing is decided by this
> addition, and nothing in it is designed. No archive copy was made.
>
> **Revised 2026-11-24, after your message of that day:** the message did six things. It began: "Give me a list of
> all the remaining 60 points. I will answer as many as I can." That list is the document that §15 links. Counted,
> it has 61 points, the ten included. Of the removal it said: "As for the old ApplicationModel removal, I had a
> separate thread do this." On that day the removal was not on the main branch (§1). It answered five of the ten
> questions I had listed as blocking a first build or a first deploy. It asked a question back on four of them, and
> of the tenth it said that you were not sure what the question was. It changed the AppHost surface in two ways. And
> it ended: "As a side note, defer any decisions. Let's not get ahead of ourselves before we even have at least a
> basic provisioning with the ResourceManager and AppHost." So no decision card is open any more, and I post none
> until the ResourceManager and an AppHost provision something. The card of decision 19, which had been open since
> 2026-11-18, is withdrawn. Your five answers came in a message and on no card. I record them in your words, as your
> direction, in §1 and in the rows and questions of §15 that they touch: the developer opens a Database program's
> SQL port in code; for now anyone may connect, to every resource, with a pin to revisit; a connection secret holds
> the entire connection string; how long a deploy waits for a resource is metadata that its provider gives the RM at
> registration; and a declaration that only names a program waits for that program. Each leaves something open,
> which §1 names, the first by your own words: how a port that a program binds is mapped and exposed. On decision
> 19, where the size and placement of a workload come from, you asked back: "Are you referring to the volume size
> and node selection? If so, that should be defined in code." I asked which reading you meant, and that is
> unanswered, so the sentence settles nothing yet. The two changes: a callback where the object stood,
> `app.<Provider>.Add("{name}", options => { });`, and `Assimalign.Cohesion.Fabric.Providers` as the root namespace
> of the provider packages. Every line of AppHost code in this document, in the compiled surface and in the example
> is respelled, and the six BookStore AppHosts print the same run as before. The price is larger than I told you
> when I answered. I said that the callback loses the compiler's check of a missing project. Compiled, it loses the
> check of twenty required members of seventeen types, of a member written twice and of a write after `Add`. The
> stubs refuse all three when the AppHost runs, on a local run, `emit`, `what-if` or `deploy`, and a build alone no
> longer finds them (§0, point 24; §11.4). Mine and **[proposed]**, because your sentence spoke of a provider's
> `Add`: that every declaring verb takes the callback; that a map, a list, a tier, the hatch and a platform block
> are still written `new() { … }`; how each refusal is worded; and that the application builder, the fabric areas
> and the platform packages declare their AppHost types in the namespace you named for provider packages. One point
> is open and I do not put it to you now: what a type requires could be a parameter of the verb, which the compiler
> would check again (§11.4, open questions). Of the namespace you wrote "Probably should make this a rule as well."
> That rule is not written, because no repository file has changed; §12.4 says where it goes. Changed: this block,
> "How to read this", §0 (points 8, 9 and 10, and the new point 24), §1, §4.3, §6.2, §7.5, §7.8, §8.3, §8.7, §8.10,
> §11.4, §12.2, §12.3, §12.4, §13, §15 and the last paragraph of the Appendix, and every C# line of an AppHost
> wherever it stands. A sentence or a table cell changed its spelling in §2 and §8.2. In the surface, `SURFACE.md`
> gained a section 0 and its two tables of refusals were made again, and in the example the six AppHosts and the
> README changed. The document as it stood before this revision is in [the
> archive](archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-before-callback.md), and the surface and the example in
> the object form are `archive/apphost-surface.object-form.tar.gz` and `archive/bookstore-v2.object-form.tar.gz`.
>
> **Revised 2026-11-24 a second time, after your three messages of the early afternoon:** at 13:10 UTC you gave the
> reason for the callback: "My reasoning was in regards to being able to run logic in the callback, which I foresee
> as a need eventually". I answered that the logic is worth keeping and that what a type requires should not depend
> on it. At 13:14 UTC you proposed two overloads, an object and a callback with the project as a type argument, and
> I recommended the pair with the type argument on both. At 13:19 UTC you decided: "Okay I like this design! Let's
> use it." In the same message you asked why what a type requires could not be type parameters like the project. So
> every declaring verb now has two overloads, and the project of a program is the verb's type argument in both:
> `app.Web.Add<Projects.BookStore_Orders_Api>("orders-api", new() { … })` and
> `app.Web.Add<Projects.BookStore_Orders_Api>("orders-api", options => { … })`. That reverses decision 26, which was
> mine and yours to reverse. Every AppHost listing in this document, the six compiled AppHosts and the example were
> written in the object overload at this revision (the third revision, below, moved one of the six to the callback
> overload); this document shows the callback overload only where a passage is about it (§0, §1, §11.4 and §15). The
> callback overload of every verb is compiled beside them, in `spellings/`, and the six BookStore AppHosts print the
> same run as before. Yours: the two overloads, and the project as a type argument. Mine and **[proposed]**: that
> the type argument is on both overloads, where your sketch had it on the callback overload alone; that every
> declaring verb has both; that what a type requires is an ordinary argument of the callback overload, before the
> callback, which is my answer to your question and is not confirmed; an attribute that keeps `new() { … }` from
> being ambiguous between the two overloads; and that `Projects.X` is a type for a program and stays a value for an
> AppHost project. Most of the compiler's checks of 2026-11-23 are back, in both overloads. Two are not, and §0,
> point 25, says which: a write after `Add` compiles in both overloads and is refused when the AppHost runs, and a
> project type written by hand compiles. The compiler's words are worse in one place as well: a missing project is
> CS0411, which does not say that a project is what is missing. Changed: this block, "How to read this", §0 (points
> 8, 9, 10 and 24, and the new point 25), §1, §2, §7.5, §7.8, §8.2, §11.4, §12.4, §15 (rows 16, 25 and 26, and a
> note above the table) and the last paragraph of the Appendix, and every C# line of an AppHost wherever it stands
> (§7.4, §7.10, §8.5, §10.6, §11.2). A diagram's label changed in §11.1. In the surface, `SURFACE.md` section 0 is
> written again and its tables of refusals are made again, and in the example the six AppHosts, the README and the
> comments of eleven other files changed. The document as it stood before this revision is in [the
> archive](archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-before-two-overloads.md), and the surface and the example
> in the callback-only form are `archive/apphost-surface.callback-form.tar.gz` and
> `archive/bookstore-v2.callback-form.tar.gz`.
>
> **Revised 2026-11-24 a third time, after your message of 16:03 UTC:** you wrote "How about just update one zone
> with the callback to demo the two options." and that you had typed your decisions into the open-points document:
> "If it is prefixed with "Decision:" then I've made up my mind. If it's prefixed with "Question:" that means I need
> more context. If it is blank I'm still reviewing." The zone is my choice: Users. Its AppHost is now written in the
> callback overload, in the example and in the compiled surface (`users/`), and it prints the same run as before.
> The object spelling of the same four declarations stays compiled in `users-object/`, and the measurements still
> count that one. The other five AppHosts and every AppHost listing in this document stay in the object overload. In
> the open-points document you typed 31 answers and one question. §1 records them, each in your words, and §15 marks
> the rows and the questions they reach. One of them goes against what I leaned to: a resource will be able to wait
> for another that it reads nothing from ("Yes, we should probably include a `DependsOn(..)` API just to be safe.").
> This revision records the 31 and builds none of them: §1 says for each what it will change, and which passages of
> this document still say the older thing. Twenty-three points are still empty, and your answer of the morning on
> CPU, memory and node selection still waits for my question back. Changed: this block, "How to read this" (one
> row), §1, §6.2, §7.1, §7.10, §11.4 and §12.1 (a sentence or two each) and §15. In the surface: `users/`, the new
> `users-object/`, `SURFACE.md`, the README and four tools. One of the four, `tools/check-grants.py`, could not read
> `Add<Projects.X>(` since the second revision of this day and reported grants as missing; that was my error, and it
> is corrected. In the example: the Users AppHost and the README. The document as it stood before this revision is
> in [the archive](archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-before-open-points-answers.md).
>
> **Revised 2026-11-24 a fourth time, after your message of 16:51 UTC:** I had named five places where your answers
> ran against the design, and you answered each (§1). Two answers of the open-points document are taken back. There
> is no `DependsOn` in the first version: "Agreed with your recommendation on `DependsOn`". And, by my reading of
> "I'm actually still fine with telling them nothing in what actually changed.", the record of a change made through
> the API does not keep the value from before. A database is not renamed in place: "this would require a backup, a
> redeploy of a new instance then a restore". The type argument stands: "Yes keep the new typed argument design."
> And you wrote "Let's go ahead with the rename", so the five portable types that run no program are fabric
> resources everywhere: in this document, in the stubs, where the base class is `FabricResource` and a printed run
> says `fabric`, in `SURFACE.md` and in the example. "Virtual" now means a platform's own object and nothing else.
> The six AppHosts did not change, since the words appear in none of them, and the 77 programs that must not compile
> were run again. Changed: this block, "How to read this" (one row), §1, §6.2, §7 (its introduction, §7.1, §7.3,
> §7.4, §7.10), §10.5, §11.2, §11.4 and §15. The document as it stood before this revision is in [the
> archive](archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-before-fabric-resources.md).
>
> **Approved 2026-11-24, at 19:02 UTC:** you wrote "I'm going ahead and approving the V2 design." and "I want to
> start building out the new design now." The build starts with the removal of the old ApplicationModel and runs in
> stages that a separate tracker lists (§1). From here on this document is the reference for that build. You also
> wrote "I've answered as many decisions as possible." I read that, with your word of the same morning to defer any
> decisions, as follows: what §15 still lists as open or **[proposed]** is built as proposed, and you review it in
> the code. That reading is mine. In the hour before the approval you said two more things in the thread, which §1
> records: a platform's package may expose that platform's own operations, called through the ResourceManager as
> actions, and a bridge package for a database's backup and restore, which you asked about and then dropped
> ("scratch the idea"). Changed: this block, "How to read this" (one row), §1 and the first paragraphs of §15. The
> document as it stood before this revision is in [the
> archive](archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-before-approval.md).
>
> **Inputs:** v1; your review answers of 2026-11-18; a code read of `cohesion` and `cohesion-platforms`; published
> precedents (Aspire, Cluster API, kubeadm, Helm, Crossplane v2, Radius, Azure RBAC, GCP folders); and two
> adversarial critiques of the draft, whose fixes are folded in. For this revision: your direction and your choice
> of 2026-11-18 (§1); a panel that compiled four shapes, with blind readers and three judges; the compiled sections
> surface (six BookStore AppHosts and, as counted on 2026-11-18, 62 programs the compiler must refuse and 143 guard
> cases) with its reference, `SURFACE.md`; and a second, independent misuse review of the finished surface. The
> surface and `SURFACE.md` are in [apphost-surface/](apphost-surface/), beside this document. For the revision of
> 2026-11-19: your answers of that day (§1); 24 cases tried against the rule (§6.1, "The 24 cases"); and Azure
> Resource Manager's documented behaviour on Microsoft Learn. For the revision of 2026-11-21: three decision cards
> and your two messages of 2026-11-20 and 2026-11-21 (§1); `ROLES_PROPOSAL.md`, the roles design you accepted, with
> its comparison of the designs you did not choose; and the documented rules of Azure, Google Cloud and Kubernetes
> for custom roles and for handing out rights, quoted in §10.6. For the revision of 2026-11-22: your answer of that
> day to a decision card (§1). For the second revision of 2026-11-22: your message and your two answers of that day
> to decision cards (§1); the store design document, the separate design of cross-resource Web and data
> dependencies, from which §8 takes the store's shape; and the identity AppHost with its database, compiled on the
> surface. For the eight records that follow it: your seven further answers to decision cards, four of 2026-11-22
> and three of 2026-11-23, and your message of 2026-11-23 on an eighth card, with your two questions and my two
> answers before it (§1). For the passage added on 2026-11-23 between the sixth and the seventh of those records, on
> what else the order could be (§6.2): Aspire's, Bicep's and Kubernetes' published documentation. For the passage
> added on 2026-11-23 between the last two of those records, on the one line of a declared database's program
> (§8.3): a read of the Database area's code and of the Database project templates on main as of that day. For the
> passage added on 2026-11-23 after the last of those records, on who opens the SQL port (§8.3): a second read of
> the same code. For the revision of 2026-11-24: your message of that day (§1), and the surface compiled again in
> the callback form: the six BookStore AppHosts, 70 programs the compiler must refuse and 189 guard cases. For the
> second revision of 2026-11-24: your three messages of that afternoon (§1), and the surface compiled again with two
> overloads on every verb: the six BookStore AppHosts, 77 programs the compiler must refuse and 193 guard cases.
>
> **Tags:** **[Certain]** read in code or docs · **[Likely]** strong inference · **[Guessing]** filling a gap.
>
> **Companion:** [OLD_APPLICATION_MODEL_REMOVAL_INVENTORY.md](OLD_APPLICATION_MODEL_REMOVAL_INVENTORY.md) lists the fresh-start removal, file by file.

## How to read this

| Section | Answers |
| --- | --- |
| §0 | What you probably don't want to hear |
| §1 | Your answers, and what each one decided |
| §2 to §4 | The whole shape, what is removed, the resource model |
| §5 | The ResourceManager, its management routes and error bubbling (your risk 1) |
| §6 | Risks 5, 7 and 8, each with a worked example. §6.1 states your rule of 2026-11-19 for deploys and the API: what happens to a change made in a UI. Since 2026-11-21 it also says what a deploy leaves alone and who may make such a change (decisions 35, 38 and 41). Since the second revision of 2026-11-22, §6.2 also says in which order the RM brings up two declared resources when one reads the other (decision 47, which you decided on 2026-11-23) |
| §7 | Providers, fabric, and platform extensibility (your virtual-layer note 1). §7.10 is new: physical, fabric and virtual resources, predefined workloads, and the one hatch |
| **§8** | **Your core question: IdentityHub embedding Database, compute and network per tier, and "code-generate the database app".** Since the second revision of 2026-11-22 it holds both forms you chose that day: a hub's private database, which is the default, and a database the application declares for the hub, both built from one hub package (decision 46) |
| §9 | Bootstrapping the ResourceManager (risk 6, needed before sign-off) |
| §10 | Grouping and permission scopes (risk 9). §10.5 has the break-glass hold, which you accepted on 2026-11-21 (decision 35). §10.6 holds the roles design you decided on 2026-11-20 and 2026-11-21: permissions narrower than write, the predefined roles, custom roles, and the rules for handing out rights |
| §11 | The AppHost, redesigned. §11.2 shows the orders AppHost with the role it defines and the settings on-call may change. §11.4 answers "a declarative coding design": the sections surface you chose on 2026-11-18, what it costs, and how a platform's own object is written with the same statement (rule 3). Since 2026-11-24 a declaration has two overloads, an object and a callback, with the project of a program as a type argument, which are your decisions of that day (that every declaring verb has both, and that both take the type argument, is my reading, **[proposed]**), and §11.4 says what they cost |
| §12 to §15 | Build and rule impact, prerequisites and order, top risks, decisions I need. In §15, decisions 29, 35, 38 and 40 to 44 are decided since 2026-11-21, and decision 39, decision 45 and decision 36 are **[proposed]** and wait for your word, but for two parts of decision 36: its first sentence, which you decided that evening, and what the RM says about a change made through the API, which you decided on 2026-11-22. Since the second revision of 2026-11-22, rows 1 to 7 of "Before sign-off" are decided, rows 8 and 9 came back to you in a smaller form, of which you decided row 8 that evening and row 9 on 2026-11-23, in two answers, so that all nine rows are decided, and two rows are new: decision 46, IdentityHub's database in both forms, of which you decided that both exist, which is the default and, later on 2026-11-22, that the developer writes the project of a declared database, that such a database ships in the first version without a restore through the RM, that a hub's choice between the two forms is locked at its first deploy and, on 2026-11-23, that the hub's package supplies the database's name inside the engine, and decision 47, which you decided on 2026-11-23 for a resource that reads another (decision card, "References set the order"). On 2026-11-24 you said to defer any decisions until the ResourceManager and an AppHost provision something: no card is open, and five rows and questions of §15 carry your direction of that day. Later that day you typed 31 answers into the open-points document: §1 has them in your words, and the rows and questions of §15 that they reach say so. At 19:02 UTC that day you approved v2, and the build began (§1) |

Since the second revision of 2026-11-22 a hub keeps its data in one of two forms. Every diagram and every example
outside §8 shows a hub on its private database, which is the default. What differs for a hub whose declaration names
a database is in §8.

Since 2026-11-24, "waits for your word", "needs your answer", "waits for an answer" and "§15 asks" mean anywhere in
this document that a point is not decided, and not that I am asking. You deferred every decision that day (§1, §15).

---

## 0. The uncomfortable part first

1. **[Certain] There is no "embedded but out of process" for free.** A database tier in its own pods is a second
   program, with its own image, its own upgrade outage and its own data-migration story. v2 makes it cheap to
   declare (one resource type, generated packaging), not cheap to run. The engine has one writer per root and no
   replication (`docs/resources/Database/DESIGN.md:155`: log shipping is post-MVP). So every change to the
   store's revision is a full outage of that composite. Since the second revision of 2026-11-22 a hub may run on a
   database that the application declares instead (point 23). That changes none of this: it is the same engine with
   one writer, in a second program that a developer writes, and a change to that database's revision is an outage
   of the hub that reads it.
2. **[Certain] I'm pushing back on part of your `UseSqlDatabase(...)` idea.** Program.cs can configure how
   IdentityHub *uses* its store: timeouts, pool size, retention. It cannot configure the store *process*:
   durability, buffer pool, disk, nodes. Those go in the `Store = new() { ... }` block of the AppHost's IdentityHub
   declaration (§8.5). The store process runs no consumer code and must not restart when Program.cs changes. Reasons
   in §8.6.

   **Note of 2026-11-22.** You have turned part of this around (§1). The pushback stands for a hub's private
   database, which is the default: its settings are in the `Store` block. That is row 8 of §15 in its smaller form,
   which you decided on 2026-11-22 (decision card, "In the AppHost, on the hub"; §1). Where the private database has
   a process of its own, that process runs no consumer code and does not restart when only the hub's own code
   changes. Where the environment places it inside the hub's process, it restarts with every release of the hub
   (§8.6). The pushback no longer holds for a hub whose declaration names a database. There the process that holds
   the data is a Database program, which calls the hub's database package. Your developer writes that program: I
   read your sketch that way, and you decided it on 2026-11-22 (decision card, "Developer writes it"; §1). The disk,
   the size and the backup policy are on the database's own declaration, and durability and the buffer pool are set
   in that program (§8.5, §8.6, decision 46). In both forms the hub's Program.cs configures only how the hub uses
   its store. The reasons of §8.6 against consumer code beside identity's data did not go away: where the private
   database has a process of its own, they are the reasons that it is the default (point 23). In the `embedded`
   placement the hub's own program shares the process with the data (§8.6).
3. **[Certain] IdentityHub is not ready to be the control plane's identity provider.** Today it:
   - runs only on loopback in Local. Anywhere else its constructor throws for lack of a TLS source
     (`IdentityEndpointService.cs:66-84`);
   - uses its bind address as its issuer (`_issuer = endpoint`), so tokens would say `iss=https://0.0.0.0:8443`;
   - supports client secrets only, generates its signing key into a file, and keeps device codes in memory;
   - has no directory: no store of users, groups or memberships.

   Each of these blocks the ResourceManager before any composite work starts (§13).
4. **[Certain] The Database area keeps shipping format fences that say "recreate".** Storage format 4 refuses
   every other format with no upgrade path. SQL format 39 with compiled-schema v12 says "rebuild and recreate".
   There is no public backup or export API (`IStorageBackupManager` was deleted). So every stateful tier, the
   ResourceManager's own included, needs a logical export and import that Cohesion builds and tests across each
   release. So does every database that an application declares, and since the second revision of 2026-11-22 that
   can be the database of a hub (point 23).
5. **[Certain] Neither platform pair can run state today.** Kubernetes deploys only Deployments and Services;
   StatefulSet, PVC and Secret are on its Backfill list. Docker has no volumes. Volumes, secrets, one-shot tasks
   and single-instance workloads are the first platform work, ahead of everything stateful in this document.
6. **[Likely] Per-application permissions and a shared Kubernetes namespace cannot coexist.** If every
   application in an environment shares one namespace, a Contributor on one application can mount another
   application's Secret through a raw platform field. v2 gives each application its own namespace (§7.6). The
   cost: moving a stateful resource between applications becomes a redeploy.
7. **[Certain] The platform drivers now run inside the long-running, NativeAOT ResourceManager.**
   cohesion-platforms waived AOT because gateways were deploy-time tools, and today's drivers use
   `KubernetesClient` 17.0.14. The RM needs either a thin AOT REST client or a written AOT exception (decision 7).

**About this revision, the AppHost surface (§7.10, §11.4):**

8. **[Certain] The shape you chose came last on misuse resistance as it was delivered.** The panel's misuse judge
   scored sections 4 of 10, below the other three shapes (7, 6 and 5): 16 of the 19 misuse programs that compiled
   ran to the end without a word, and two threw a NullReferenceException. After the surface was finished, an
   independent reviewer tried again with 74 programs and 475 lines: 111 lines still ran silently and 16 crashed.
   After the fixes the surface had 62 cases the compiler refuses and 130 wrong lines that throw where they are
   written, each with a sentence that says what to write. Those are the counts of 2026-11-18. For this point and the
   next, `SURFACE.md` §5 and §10 hold the counts as they are now. After the second revision of 2026-11-22, which
   added the cases for a hub's database, they were 73 programs the compiler refuses and 180 guard cases, of which
   159 were refused on their line and 21 showed that a right spelling holds. After the revision of 2026-11-21 those
   four counts were 69, 170, 152 and 18. With the callback of the morning of 2026-11-24 they were 70, 189, 166 and
   23: three programs left the compiler's list because they compiled, and what they tried was refused when the
   AppHost ran (point 24). Since the two overloads of that afternoon they are 77, 193, 167 and 26 (point 25). The
   reviewer's lines were counted on 2026-11-18 and not again since. Of those that had compiled and run, 20 were then
   compile errors, 86 threw on their line, and 31 still ran: the reviewer's controls, three `RunAsync` argument
   lines that now return exit code 2, and what `SURFACE.md` §7 lists as declined. That list is work for the real
   implementation: analyzers, and checks that only emit or admission can make (§11.4).
9. **[Certain] It did not make the files dramatically shorter.** The six BookStore AppHosts went from 332 code lines
   to 259, which is 22 percent. The orders AppHost did not shrink: 66 lines became 67, with one resource more (a
   network policy). What sections removed is characters (17734 to 10438, 41 percent) and platform noise: 59 lines
   contained the word `Kubernetes`, and 13 do now (`SURFACE.md` §10). The line and character counts are those of
   2026-11-18. The role definition and the operable setting of 2026-11-21 added eight lines to the orders AppHost,
   which then had 75. The database that the identity AppHost declares since the second revision of 2026-11-22 added
   two lines to that file, which went from 28 to 30. With that the six had 269 code lines and 10900 characters. As
   callbacks, in the new namespace, they had 273 and 11818 on the morning of 2026-11-24. Since that afternoon the
   project is the verb's type argument, and they have 257 and 10786: twelve lines fewer than on 2026-11-23, one for
   the project of each physical declaration, and 114 characters fewer, although the longer `using` line added 54.
   That is 23 percent fewer lines and 39 percent fewer characters than the builder files. The orders AppHost has 73
   lines and the identity AppHost 28. The price is the width of a head: a program's declaration starts with a line
   of up to 92 characters, where the widest was 54.
10. **[Certain] Sections scored lowest of the four shapes on reading like Bicep:** 5 of 10 from the reader's lens on
    "declarative and Bicep-like". A statement was a verb on a builder then, `app.Database.Add("orders-db", new()`,
    and since your decision of 2026-11-24 a second overload is a verb on a builder with a callback,
    `app.Database.Add<Projects.BookStore_Orders_Database>("orders-db", options =>`. Nobody scored that form. The
    panel scored the first, and the panel's chair recommended Bicep-like declarations for that reason. You chose
    sections in your own words (§1), and this document does not reopen the choice. §11.4 records what it costs.
11. **[Certain] Predefined workloads cost a provider package per area.** BookStore alone needs six that do not
    exist (Web, LogSpace, ConfigurationStore, MessageHub, Rezolvr, VpnGateway), and the repository has eighteen
    areas. Default 15 said composites start with IdentityHub. Decision 18 replaces it (§7.8, §7.10).
12. **[Certain] What the type decides is no longer visible in the file.** Ports, probes, the node pool, CPU and
    memory, the storage class and the one-instance rule of a local run are decided by the resource type, the
    environment or the platform. A reader of the file alone cannot answer "which port" or "how much memory". So
    `emit` and `what-if` must print every effective value with its source. That is a requirement of the model, not
    a convenience (§7.10).

**About the revision of 2026-11-19, the deploy rule (§6.1):**

13. **[Certain] Under your rule a routine deploy undoes an emergency change, nothing stops it, and since 2026-11-22
    nothing tells the person who made it.** Someone changes a setting on `orders-api` through the API or the UI during
    an incident. That is a holder of `{type}/write` (an Owner, a Contributor or the pipeline) or, since 2026-11-21,
    the on-call group with Operator, when the key is operable (decision 41, §10.6). The next merge runs the pipeline,
    the document does not say what was set, and the deploy makes the resource what the document says. That includes a
    setting the code never mentions: the document leaves it out, so it goes back to its default. The server never
    refuses because of a PATCH. All of that follows from the rule you chose, and Azure's own documentation calls the
    opposite expectation a common misunderstanding (§6.1 has its words). On 2026-11-22 you decided what the RM says
    about it: nothing (decision card, "Tell them nothing", §1). The answer to the PATCH says nothing about a later
    deploy, nothing lists the change, and the CLI has no gate that a pipeline could turn on. On-call learns that a
    pull request was needed only when the change is gone. A deployer sees a line in `what-if` that the pull request
    did not write, because the pull request's own `what-if` ran before the change existed, and nothing says where it
    came from (§6.1; that the line is printed is **[proposed]**). What protects such a change from a deploy is the
    hold alone, which you accepted on 2026-11-21 (decision 35): a hold, which is a timed pause of reconcile (§10.5),
    freezes what runs. A hold protects a change only if the change was applied before the hold was set. Beside the
    hold stands what was always true: a lock or a grant made through the API is not spec, and a type may mark a field
    as not patchable. In exchange the RM computes no list and keeps no operation for the sake of one, the CLI has no
    gate, and the answers of the API are simpler. A change that must outlast a deploy goes into the code. The roles
    design made this point reach further: more people can now make such a change, and the on-call group that makes it
    at night does not hold `pause`, so it cannot set the hold itself (point 15). Your message of the evening of
    2026-11-21 has a sentence on this point: "If the developer does not carry out the code change that they made via
    the Web API then that is their own fault" (§1). By my reading it says that whoever wants the change to last
    carries it into the code. It decided nothing about whether the RM tells that person. Your answer of 2026-11-22
    did.

**About the revision of 2026-11-21, the roles (§10.6):**

14. **[Certain] The custom roles you chose are the smaller half of what on-call needs.** The larger gap was in the
    permissions. A type had one `write`, a PATCH of any field needed it, and no operations role held it. Every spec
    field may be patched unless its type marks it, so any role that let on-call change a setting, predefined or
    custom, would also have let it change what runs. The design therefore puts permissions first: three narrower
    rights beside `write`, and predefined roles that hold them. A custom role comes second, and the one case in this
    document that needs it is a DBA group that grows a volume (§6.1). Your card named a role table, a route and one
    more block of code. What you also accepted on 2026-11-21 is larger: one more permission per type and one per
    part, seven permission names beside them, seven error codes and two new events (§13).
15. **[Certain] Every assignment of Operator gains a write at the upgrade.** Operator now holds `*/settings/write`,
    on each type whose provider lists a key. Whoever assigned Operator when it could not change a setting has, after
    the upgrade, assigned a role that can. The right reaches operable keys only, and what is operable is the word of
    whoever listed the key. Operator still holds no `pause`: keeping an emergency change through the next
    deploy takes a second role, Incident Responder (§10.5).
16. **[Certain] A deploy of one application widens what other people's assignments allow.** A declaration may list
    its own settings as operable. A deploy of orders that lists a new key lets everyone who holds Operator on that
    resource change it, people the access file or a UI gave the role included. Orders cannot narrow the role in
    return. The platform team can, with a deny of `settings/write`, and a deny has the scope of the environment or a
    group, so it reaches every application of that group. `what-if` lists the keys a deploy adds and removes.
17. **[Certain] A custom role changes at an RM upgrade without its author acting.** It follows its base. When a
    provider marks one more action `Operate`, every role based on an Operator gains it, and an event
    (`RoleExpanded`) is the only notice. The copy you did not choose goes stale, but nothing in it changes unseen.
18. **[Certain] An Access Administrator can make itself Operator anywhere in its scope.** That is what `delegate`
    costs, and with point 15 that Operator changes operable settings. Contributor and above still take an Owner.
19. **[Certain] The first version is strict, and five things it cannot do.** A UI cannot assign a custom role: an
    assignment made through the API names a predefined role, so a narrow right handed out from a UI is only as narrow
    as a predefined role. Nobody defines a role through the API. A pipeline cannot hand out a Sensitive action that
    it does not hold itself, so the first assignment of Incident Responder or of a provider's Administrator is an
    Owner's own request, with `--escalate`. An assignment has no end time. And on-call cannot change a setting that
    nobody marked: such a key waits for a deploy or for a person with `write`.
20. **[Certain] On-call gains nothing on a type until its provider does its part, and none has.** Each provider has
    to list its operable settings, its reserved sections, its parts and its actions with `Operate` and `PatchesSpec`,
    and write out its roles. Until then Operator and a provider's own Operator gain nothing on that provider's types.
    The Database provider has neither the `storage` part nor a `backup` action yet.
21. **[Likely] No resource manager I know checks a PATCH key by key inside one field.** The nearest precedent is
    Azure's separate permission for a web application's settings, which covers every setting of the application and
    not a list of keys (§10.6). So the operable keys are this design's own, and a UI needs a page for them that it
    does not have: per resource, the operable keys and who listed each.
22. **[Certain] Five of the decisions you made read a document that the RM keeps because you said so.** Decisions 35,
    38, 41, 43 and 44 read the last deployed document: for what a deploy deletes, for the range that `scale` stays in,
    for the operable keys a declaration lists, and for which roles and assignments a deploy has to check. Keeping that
    document is the first sentence of decision 36, which the second card had left out. I asked you that evening, and
    you answered "Yes keep one document." (§1). The price is one stored document per application, to store, migrate
    and back up. On 2026-11-22 you decided that the RM says nothing about a later deploy undoing a change made through
    the API, and that nothing lists such a change (point 13). The rest of decision 36 stays **[proposed]**, and §1
    lists it. Among its parts are what `what-if` and a deploy print, the lease per application and all-or-nothing
    admission.

**About the second revision of 2026-11-22, IdentityHub's database (§8):**

23. **[Certain] Having both forms means two of everything that touches a hub's data, and the declared form is the
    weaker of the two in five ways.** The first cost is the card's own ("Both, hidden by default"), and you accepted
    it with your answer: "Upgrade, backup and restore are tested on two paths." The others are my consequences of
    that answer, and the rule behind each is **[proposed]** (decision 46), but for four bullets. The first: the card
    "Yes, locked at first deploy" said it, "Once deployed, a hub cannot switch between the hidden and a declared
    database, even while empty or on a developer's machine.", and you decided that lock the same day (§1). The
    second: the card "Developer writes it" named that cost, "so a program your developer wrote holds identity's
    data.", and you accepted it with your answer of the same day (§1). The third: the card "References set the
    order" said it, "In one application the RM creates or updates a resource once what it reads is Ready. Across
    applications your pipeline orders them.", and you decided that order on 2026-11-23 (decision 47; §1). The
    fourth: the card "Yes, ship without it" said what stands in, "a restore there is an export and import by hand,
    and a destructive schema change is approved in the database program.", and you accepted that for the first
    version (§1). That the hub's three store actions are refused there, and the code `StoreNotOwned`, stay
    **[proposed]**. The first of the six bullets holds for both forms. The other five are the five ways:
    - **A hub keeps the form it had at its first deploy, and nothing moves it in the first version.** You decided
      that lock on 2026-11-22 (decision card, "Yes, locked at first deploy"; §1): "Once deployed, a hub cannot
      switch between the hidden and a declared database, even while empty or on a developer's machine. To switch,
      you delete the hub and deploy it again." The rest of this bullet is mine and **[proposed]**. "Declaring a
      database replaces it" holds for a hub that has not been deployed yet. The form is fixed during the hub's first
      deploy, as soon as its database is up with identity's schema in it, which is before any user exists. This
      document calls that moment the hub's first data. From then on a deploy that adds, removes or changes the
      database is refused with `PlacementImmutable`, as a change of placement always was (§8.2, §8.11). A hub that
      is deleted and deployed again in the other form starts empty, and its old data stays where it was: a team that
      starts on the private database and wants to own the database a year later exports and imports by hand. Where
      other applications read the hub, their references stand in the way of deleting it (§8.13, point 6). Whether a
      later version gets a move between the two forms is an open question of §15.
    - **With a declared database, consumer code runs in the process that holds identity's data.** That process is the
      developer's Database program. It calls the hub's package, and it may do whatever else a program does. It is the
      developer's choice, and it is what point 2 argued against.
    - **Two programs have to be deployed in order,** the database before the hub that reads it. Inside one
      application the RM orders them: you decided that on 2026-11-23 (decision card, "References set the order";
      §6.2, decision 47). Across two applications nothing waits and the pipeline orders the two deploys, as the same
      card said. A hub that starts against a database without identity's schema says so and does not serve. That
      check is mine and **[proposed]** (§8, decision 46).
    - **The RM offers no restore and no schema approval for a declared database.** The hub's `restore`,
      `rollback-store` and `approve-schema-change` act on a private database only, and on a hub that names a
      database they are refused with `StoreNotOwned`. Backup, restore and schema approval are then the Database
      resource's. This document names two actions of the Database type: `backup`, which its provider does not have
      yet (point 20), and `rotate-credentials` (§6.2). It names no `restore` and no `approve-schema-change` for that
      type, and no predefined role of `Cohesion.Database` holds a Sensitive action (§10.6, and the open questions of
      §15). You decided on 2026-11-22 that the first version ships so (decision card, "Yes, ship without it"; §1): a
      restore there is an export and import by hand, and a destructive schema change is approved in the Database
      program.
    - **Whoever may operate or delete databases at that scope reaches identity's database,** unless a lock and role
      assignments on it say otherwise. A private database is a private child of the hub: lists skip it, and it stands
      below the hub's own deny (§10.5). A declared one also has one connection secret, and every reader of it can
      read and write identity's data (§8.10). What a delete can still reach is in §8.13, point 10.
    - **Its durability and its buffer pool are in no AppHost.** A database declaration has no member for either, so
      with a declared database the database's program sets both, and no AppHost and no document shows them.

    Three of these rest on a reading of your sketch that you confirmed on 2026-11-22 (decision card, "Developer
    writes it"; §1): that the Database program of a declared database is a project the developer writes. They are
    the second bullet, the last one, and the database's name, on which two programs had to agree until you decided
    on 2026-11-23 that the hub's package supplies it (decision card, "The hub's package supplies it"; §1). So the
    second bullet and the last one stand. Of the name, what stands since 2026-11-23 is the cost that the card named:
    the program does not show it (§1). The second answer on the card of 2026-11-22 on who writes the project,
    "Cohesion ships it", a ready program that Cohesion ships and an AppHost adds with one line, would have taken
    away the second bullet and the question of the name, turned the last bullet into a question of members on the
    declaration, and given Cohesion one more program to build and to ship.

**About the two revisions of 2026-11-24, the callback and the two overloads (§11.4):**

24. **[Certain] The callback you asked for on the morning of 2026-11-24 took a check away from the compiler, and
    more of it than I told you. The two overloads of that afternoon gave most of it back (point 25).** With an
    object after the name, a declaration without its project did not compile. With a callback alone, Cohesion
    created the options and the callback filled them, so the compiler could not know what a callback must write. I
    told you that morning that the callback loses the compile error for a missing project. Compiled, it was more:
    twenty required members of seventeen types, a member written twice, and a write after `Add`. The twenty were the
    project of the eight program types, an exposure's target, a gateway's listeners, the four members of an egress
    rule, a volume's size, what a network policy, a disruption budget and a vendor's monitor apply to, a manifest's
    file and a role definition's description. The stubs refused each of the three when the AppHost ran, and a build
    alone found nothing. What stays true of the callback overload: a callback is code. It can decide with a
    condition what it declares, an `async` one compiles and is refused on its line, and nothing in the shape of a
    file shows either. And in the callback overload the head of a statement differs from the builder you rejected on
    2026-11-18 by the verb's name and the type argument. What differs is below the head: the type still predefines
    the workload, and the members are one flat list that is assigned (§11.4). By my reading it is not a return to
    that builder.
25. **[Certain] Two overloads cost two checks that neither overload has, a worse message, and two spellings of
    everything.** Compiled on 2026-11-24. What a type requires is the compiler's to check again in both overloads:
    in the object as a required member (CS9035), and in the callback overload as an argument of the verb before the
    callback, which is my spelling and **[proposed]**. A member written twice is a compile error in the object
    (CS1912) and is refused when the AppHost runs in the callback. Two things are checked by neither. A write after
    `Add` compiles, in the object too, because the two overloads share one declaration type and a callback needs a
    setter where the object had `init`. The write is refused when the AppHost runs, and until 2026-11-23 it was
    CS8852. A project type written by hand compiles, because a type argument is any type that meets the constraint,
    where `new("path")` for a project did not compile. Beside those two, the compiler's words for a project are
    worse than on 2026-11-23: a missing one is CS0411, "The type arguments … cannot be inferred from the usage",
    which does not say that a project is what is missing, and a project of another area's SDK is CS0311, the long
    message that names the constraint. Decision 26 had removed both messages, and your decision brings them back.
    Four smaller costs. A project is a type, so it cannot be kept in a variable or passed to a method. The head of a
    program's declaration is up to 92 characters. A type that brings its own image has no type argument, so the
    angle brackets do not always say what runs. And `new() { … }` after the name is always the declaration, so a
    gateway's listeners, which are written `new() { … }` too, need a callback after them in the callback overload;
    without one the compiler's two errors do not say so. Every verb that declares is documented, compiled and tested
    twice. §11.4 has the table, and `SURFACE.md` section 0 the cases.

Points 14 to 21 state costs of what you decided, and point 22 states what five of those decisions needed and what it
costs. The names in them are mine and **[proposed]** (decision 45). Points 24 and 25 state costs of your two changes
of 2026-11-24, and how each refusal is worded there is mine and **[proposed]**.

---

## 1. Your answers, and what they decided

| v1 item | Your answer | Decision in v2 | Where |
| --- | --- | --- | --- |
| Risk 1 | Embed Web with predefined management routes; platform errors bubble up | The RM serves a fixed route table from its own embedded Web host. Platform faults travel as a typed `FabricFault` that keeps the platform's own text verbatim, from child to tier to composite | §5.2, §5.4 |
| Risk 2 | Scope blow-up accepted | v1's cuts are lifted: RBAC, groups, the system layer and composites are all in, shipped in a fixed order | §13 |
| Risk 3 | Covered by 1 | Service providers compose fabric children; they never call a platform | §7.1 |
| Risk 4 | No platform mixing | An environment binds exactly one platform; one RM per environment. Every document lists its target platforms, which an AppHost writes at `CreateBuilder` (decision 23) | §4.3, §7.4 |
| Risk 5 | Need context | Explained with a timeline. Stateful action writes are removed; a change made through the API is a PATCH of spec that holds until the next deploy, and a deploy makes every declared resource what the document says (your rule of 2026-11-19, below). Who may send a PATCH is in §6.1 and §10.6: a holder of `{type}/write` for any field that may be patched, Operator for operable settings, and a part's holder for that part (decision 41) | §6.1, §10.6 |
| Risk 6 | Must be solved before sign-off; a separate management layer | An ephemeral **system layer**: a `system` mode of the RM program, with its record kept on the target. No pivot, no resident agent | §9 |
| Risk 7 | Need an example | Password-rotation fan-out, solved by a reverse-reference index | §6.2 |
| Risk 8 | Need an example | AOT failure modes in code, and how code-first avoids them | §6.3 |
| Risk 9 | Explore resource-group-like options, not subscriptions | Four options compared. Recommended: nested groups held as location metadata (B2), shipped first at depth 0 | §10 |
| Virtual-layer 1 | A robust extensibility abstraction; large escape hatches are fine | Four tiers, from portable field to raw manifest. Each is a field or a resource the RM owns, never a side channel. Since 2026-11-18 an AppHost reaches them through one hatch (§7.3) | §7 |
| Virtual-layer 3 | Keep the RM in `resources/` | `resources/ResourceManager` | §12 |
| Note 1 | Code-first: the developer already knows what is needed | Providers and platforms are compile-time references: closed action catalog, generated validators, no plug-ins | §7.2 |
| Note 2 | Fresh start after approval | Removal inventory prepared, not run | Companion |
| Note 3 | Redesign the AppHost freely; remove pieces | Gateway, per-program opt-in, Definition, platform instance halves and every `Hosting.ApplicationModel` are removed | §3, §11 |
| Note 4 | Tiering is deliberate; the RM embeds IdentityHub, Database and Web | One mechanism serves both the RM and customer composites. The RM's tiers are fixed at compile time | §5.1, §8.12 |
| Note 5 | How does IdentityHub embed Database and get compute and network? | One resource type with typed tiers. The provider's pure `Plan` places them; the SDK generates the store's packaging. Since the second revision of 2026-11-22 that is a hub's private database, which is the default. A database that the application declares replaces it, and both are built from one hub package (decision 46; your answers of 2026-11-22, below) | §8 |

**Your direction of 2026-11-18.** Earlier that day you had rejected the callback builder surface: "I feel we need a
little more simpliar API design. At first glance I don't know what comes first and what APIs belong to which section
such as networking or workloads and what platform they apply to." Then you wrote:

> What I was hoping for was a declarative coding design where Workloads are predefined for given resource. For example
> I really like how bicep implements the infrastructure provisioning from a code perspective. If a developer wants more
> control on how the workload for a given resource is deployed we can expose an escape hatch.
>
> Also I'm going to use the terms physical and virtual to define resources from an abstraction layer. From a physical
> perspective I may implement the workload for a given database, but from a virtual perspective I may implement a
> resource specific to a platform such as Network Policy to control ingress and egress. Now the virtual Network Policy
> has nothing to do with cohesion which is why it's virtual. It gives the developer the elusions that a resource is
> being deployed where in actuality it's just a Kubernetes network policy deployment. However the code syntax is
> somewhat the same. This is how I see a Network Security Group deployment in Azure

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "I don't know what comes first and what APIs belong to which section ... and what platform they apply to" | The first three of the five reading rules. A file has one order. The word after `app.` is the area. A platform's name is written only where a line is for one platform | §11.4 |
| "a declarative coding design where Workloads are predefined for given resource" | An AppHost declares resources and no longer writes workloads. Every area ships a resource type that predefines its workload: ports, probes, statefulness, volume, class and default size. Decision 18, which replaces default 15 | §7.10 |
| "I really like how bicep implements the infrastructure provisioning from a code perspective" | No callbacks: a resource is one statement with its properties in `new() { ... }`. A panel compiled four declarative shapes. Which one is decision 16, below | §11.4 |
| "If a developer wants more control ... we can expose an escape hatch" | One block, `WorkloadHatch`, on a physical resource. It has three reaches and cannot change what the type owns. Decision 21 | §7.3, §7.10 |
| "I'm going to use the terms physical and virtual" | v2 adopts both words. Physical: Cohesion runs a program for the resource. Virtual: a platform's own object, since your answer of 2026-11-19. A portable type that runs no program is a fabric resource, since your answer of 2026-11-24 | §7.1, §7.10 |
| "From a physical perspective I may implement the workload for a given database" | A physical type's provider plans a private workload child. That is the mechanism v2 already had for a composite's tiers (§8), now used by every area | §7.10, §10.5 |
| "a resource specific to a platform such as Network Policy ... has nothing to do with cohesion which is why it's virtual" | **The one correction I proposed, which you overruled.** I read "virtual" as "runs no program", which made an exposure virtual too and turned "virtual" and "one platform only" into two properties. You answered on 2026-11-19 that a virtual resource is a platform's own (decision 17), and on 2026-11-24 that the five portable types that run no program are fabric resources. §7.10 follows your words since 2026-11-24 | §7.10 |
| "It gives the developer the elusions that a resource is being deployed where in actuality it's just a Kubernetes network policy deployment" | A virtual resource is a full resource to the RM, with status, operations, locks and role assignments, and what exists in the environment is the platform's own object. v2 already had this as a platform-native type | §7.1 |
| "However the code syntax is somewhat the same" | One statement shape for every kind: `app.Kubernetes.AddNetworkPolicy("orders-api-ingress", new()` beside `app.Database.Add<Projects.BookStore_Orders_Database>("orders-db", new()` (each verb also takes a callback since 2026-11-24). Decision 23 | §11.4 |
| "This is how I see a Network Security Group deployment in Azure" | Taken as the precedent for a virtual resource: something the control plane owns and tracks, with no program of yours behind it | §7.10 |

**Your choice of shape (decision 16).** A panel compiled four candidate shapes for that direction. Blind readers were
quizzed on each, and three judges scored them. The panel's chair recommended Bicep-like declarations,
`Database ordersDb = new(app, "orders-db") { ... };`. Its reasons: it was the only file that read as a list of
declarations, which is what "like Bicep" asks for, and it came first with the reader (8 of 10, sections 7.5) and
with the misuse judge (7, sections 4). The implementer's lens put it last (5, sections 6) for a static, which the
chair removed. The chair named sections the runner-up, "the alternative worth showing". You were shown the compiled
orders AppHost in the chair's shape and in sections, and you chose:

> I actually like the option C sections. I feel like `app.{Provider}.Add(..)` aligns with the design I want

That choice is final, and this document does not argue with it. **[Certain]** for each number below.

- **What sections buys.** It scored highest of the four on "less written" (9 of 10) and on "which area, which
  platform" (9 of 10), which were your two complaints about the builder surface.
- **What it costs.** It lost on two scores, reading like Bicep and misuse resistance as delivered (§0, points 8 and
  10). `new()` never names its type, so a compiler error names a type the file never wrote. `SURFACE.md` §12 lists
  fourteen costs that still hold, and §11.4 carries them.
- **Four decisions changed spellings of the file you read,** each for a defect a judge proved. `SURFACE.md` §8 lists
  every changed line. Three stand, and you may want any of them back. The fourth, decision 26, you reversed on
  2026-11-24:

| Decision | The file you read | The surface now | The defect |
| --- | --- | --- | --- |
| 25 | Two brace rules: a bare `{` after `=` for a collection, `new() {` for a block | One rule. After `=`: a value, `new() { ... }` or `[ ... ]` | Four outcomes for one habit, two of them a NullReferenceException at run time |
| 26 | The project as a type argument of the `Add` verb | The same again, by your decision of 2026-11-24. From 2026-11-18 to 2026-11-23 it was a property, `Project = Projects.BookStore_Orders_Api` | What the property had closed is open again: a missing project is CS0411, "type arguments cannot be inferred", and the head of the statement is up to 92 characters long |
| 27 | The stand-in as a type argument of `Application` | A named argument, `localStandIn: Projects.BookStore_Identity_AppHost`, required | It was the one thing a blind reader could not explain |
| 21 | The hatch was called an override, and it repeated `Scale` and `Settings` | `WorkloadHatch`, your word. Its first reach is extra ports only | The file needed a comment to announce the hatch, and one thing could be set in two places |

Two smaller differences follow from decisions, not from defects: `orders-api` has no `Size` line because small is the
type's default, and the application-scope role is `Roles.Operator` (decision 29). §11.4 has both. Since 2026-11-21
the orders file has four more things, from decisions 41 and 43: a role definition, `ordersDbKeeper`; that role in the
`RoleAssignments` of `orders-db`, in place of `Roles.Database.Operator`; the setting `Checkout:MaxLines`; and the
line `OperableSettings = ["Checkout:*"]` (§11.2).

**Your answers of 2026-11-19: the API and the deploy rule (decisions 33, 34 and 37).** You asked for a Kubernetes
NetworkPolicy resource to ship a web service that exposes the control plane's API to a UI you will eventually build,
with code-first deployment as the source of truth and the web able to override state. I answered that this web service
exists already and is the RM (§5.2), and I recommended that a provider ship types and actions and never a web service
of its own. You agreed, and in the same answer you wrote what you expect of a deploy. I then pointed out that Azure's
documentation says a deployment also resets every property a template leaves out, and I recommended that rule, with
`what-if` and the deploy listing what they undo and with the break-glass pause kept apart. You answered a second time,
and your answer named the Azure rule. Later that day a decision card asked what a deploy does when the code says 50Gi
and a PATCH has already grown the volume to 100Gi, and you chose one of its three answers.

| Your sentence | What it decided | Where |
| --- | --- | --- |
| Your agreement with the recommendation above | Decision 33. The RM serves every resource's API on its one listener. A provider, for a Cohesion type or for a platform's own object such as a Kubernetes NetworkPolicy, ships types and actions and never a web service | §5.2 |
| "a deployment should override what was done via a PATCH request" | Decision 34, first half. A deploy overrides a PATCH and never fails because of one. What I removed because of it, as my consequence and not in your words: the earlier draft's owner per field, its conflict error and its force flag. In the same answer you said that you might not fully understand the per-field owner I had described, so say so if the removal is not what you meant | §5.2, §6.1 |
| "I think your recommendation on using the Azure rule is the correct one" | Decision 34, second half. A deploy makes each resource the document declares exactly what the document says. A field the document leaves out goes back to its default, even if a PATCH had set it. Between deploys a PATCH holds | §6.1 |
| "Deploy passes, keeps 100Gi, flags it", the answer you chose on the card | Decision 37. Where a PATCH grew a volume and the code still says the smaller size, the deploy passes, the volume keeps its size, and the resource and `what-if` flag the difference until the code says the same. That this holds for every one-way field is **[proposed]** | §6.1 |

**What those answers left open.** Your two sentences say that a deploy overrides what was done through a PATCH, and
that the Azure rule holds. I read both as being about a resource's `spec`. That reading is mine, and you accepted it
on 2026-11-21 with decision 35. They do not say:

- what a deploy must leave alone: the break-glass pause, a lock or a grant that someone made through the API, an
  approval, and what the RM itself decided once and must remember (decision 35);
- what the RM stores, and what it says about a change that a deploy undoes (decision 36);
- what may be patched, created and moved through the API, and by whom (decision 38);
- what "its default" means for a type's default, for a parameter and for the environment's own document (decision 39).

§6.1 has a ruling for each, and every one was my proposal when I wrote it. On 2026-11-21 you accepted two of the four,
decisions 35 and 38, as their rows in §15 are written (below). Decisions 36 and 39 are marked **[proposed]** and wait
for your word, but for two parts of decision 36: its first sentence, which you decided that evening, and what the RM
says about a change made through the API, which you decided on 2026-11-22 (both below). Whatever a sentence says
beyond the row of 35 or 38 waits too. The card of 2026-11-19 asked one case that your two sentences left open: the
code says 50Gi and a PATCH has already grown the volume to 100Gi. Your answer to it is decision 37, in the table
above. What the card did not ask stays **[proposed]** (§6.1, §8.11): that the same answer holds for every field that
can move one way only, which fields those are, how a type marks such a field, what spec holds while the applied value
stays, and what the flag is called.

**Your answers of 2026-11-20 and 2026-11-21: the roles (decisions 40 to 44, and 29, 35 and 38).** On 2026-11-20 a
decision card asked who defines roles, and you chose one of its options. I then wrote the design that the option
needs and asked you for five answers that only you can give. You answered on 2026-11-21 in one message. The same
day a second card asked "Count decisions 29, 35 and 38 as accepted too, as the roles rest on them?", and you chose
one of its options.

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "New roles under new names", the option you chose on the card of 2026-11-20. It read: "Operator means one thing everywhere. A team writes a named role in its AppHost, based on a predefined one. Costs a role table, a route and one more block of code." | Decision 40. Nobody redefines a predefined role, and a team writes a named role in its AppHost, based on a predefined one | §10.6, "Custom roles" |
| "I'll go with all the recommendations you suggested", your message of 2026-11-21 | Decisions 41 to 44, by my reading below: the permissions narrower than `write`, the predefined roles, how a custom role works, and the two rights for handing out what you do not hold | §10.6 |
| "Yes: 29, 35 and 38", the option you chose on the card of 2026-11-21. It read: "Section 15 records them as decided as written: the Operator role, the hold with pause and resume, and what a PATCH may change. 36 and 39 stay proposed." | Decisions 29, 35 and 38 are decided as their rows in §15 are written. Decisions 36 and 39 stayed **[proposed]** on this card. Of decision 36 you have since decided two parts: its first sentence that evening, and on 2026-11-22 what the RM says about a change made through the API (both below) | §15, §6.1, §10.5, §10.6 |

**How I read your message.** This is a reading, and this paragraph is the one place that states it. Your message
answered my request for the five answers. I read it as three things: each of the five questions goes as I
recommended, the four smaller defaults that stood under the questions stand, and the design that the questions belong
to is accepted, which is what §10.6 now states. If you meant less than that, say so, and rows 41 to 44 of §15 change
with it.

The five answers, each with the decision that holds it. §10.6 gives, for each, the answer you did not choose and
what it would change.

1. Operator itself changes operable settings (decision 41).
2. A resource's declaration may mark its own settings as operable, although a deploy then changes what every holder
   of Operator may write on that resource (decision 41).
3. A custom role follows its base at an RM upgrade (decision 43).
4. Two rights hand out what their holder does not hold: `escalate`, for an Owner of the environment and only on
   request, and `delegate`, for an Access Administrator and only for Reader, Operator, a provider's Reader and a
   provider's Operator (decision 44).
5. An assignment names a custom role only from the origin that defined it. An assignment made through the API names
   a predefined role (decision 43).

The four defaults: `Cohesion.Database Operator` does not hold `storage/write`. An AppHost gives its own on-call
`pause` only through a deploy whose sender holds `pause`, or that an Owner of the environment sends with
`--escalate`. The access file may define roles. A role may have no base.

The roles design changes three things inside decisions 29, 35 and 38, and their rows in §15 carry the new text:

- **Decision 29.** Operator also holds `*/settings/write`, which reaches operable keys only. The row's "each provider
  declares which of its actions the role covers" is now the mark `Operate = true` (§7.1).
- **Decision 38.** The open point, that no operations role holds write, is closed by operable settings and parts. The
  blanket `{type}/settings/write` that I suggested on 2026-11-19 for every key of `spec.settings` is withdrawn,
  because a setting can be a VPN route (§6.1).
- **Decision 35.** The hold's exception needs `private/read` on the held resource: a holder without it only stops
  the reconcile (§10.5).

What you decided is what the design does. Two things are not decided, and both are decision 45. The names are mine
and **[proposed]**: the attributes, members, verbs, error codes, event names, store columns, route shapes and flags
that row 45 of §15 lists, and the role names Incident Responder and `{Namespace} Administrator`. The fine print at
the end of §10.6 is **[proposed]** too, rule by rule. Three points are left open and stand as questions at the end of
§15: an end time on an assignment, a way for an application to close its provider's operable keys on its own
resource, and who may renew or replace a hold. `ROLES_PROPOSAL.md` holds the comparison with the designs you did not
choose.

**Your answer of 2026-11-21 on the last deployed document (the first sentence of decision 36).** Five of the decisions
above read the last deployed document of an application, and keeping it was part of decision 36, which the second card
had left out (§0, point 22). That evening a third card asked "Accept that the ResourceManager keeps each application's
last deployed document?". Its first option read "Yes, keep the document": "Only the first sentence of decision 36 is
decided, so the five accepted decisions can be built. The rest of 36, and 39, stay proposed." The option said more
than is true. The five no longer wait for the document, and the application PUT still waits for two things in the rest
of decision 36: the lease per application and all-or-nothing admission (§15). You answered in a message, and I closed
the card on that option:

> Oh I see. Yes keep one document. Like I said code-first is the source of truth. The API changes made through a Web
> API will need a PR. If the developer does not carry out the code change that they made via the Web API then that is
> their own fault

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "Yes keep one document." | The first sentence of decision 36: the RM keeps the last deployed document of each application, as emitted. Decisions 35, 38, 41, 43 and 44 no longer wait for it. The price is one stored document per application, to store, migrate and back up | §5.3, §6.1, §15 |
| "Like I said code-first is the source of truth." | Nothing new. It is decision 34 again, in your words: a deploy makes each declared resource what the code says | §6.1 |
| "The API changes made through a Web API will need a PR. If the developer does not carry out the code change that they made via the Web API then that is their own fault" | By my reading: the RM owes a change made through the API nothing beyond the next deploy, and whoever wants it to last puts it into the code. The server refuses no deploy because of such a change (decision 34, §6.1). The hold of decision 35 stands as it was; the proposed CLI gate of decision 36 stood until your answer of 2026-11-22 (below). No rule changed with this sentence | §0 point 13, §6.1 |

What your last sentence left open was whether the RM tells the person what the next deploy will undo. I put that to
you on a card the same evening, and on 2026-11-22 you answered: it tells them nothing (below). The price is in what
the sentence assumes, that the person who made the change is the developer who can open the pull request.
**[Certain]** Since the roles of 2026-11-21 that is not always so: the on-call group changes operable settings
(§10.6). **[Likely]** A UI will be used by people who do not write the AppHost. **[Likely]** When another person's
merge undoes an on-call change an hour later, the person at fault by your sentence may never have been told that a
pull request was needed.

**Your answer of 2026-11-22: what the RM tells whoever changes a resource through the API (part of decision 36).** On
the evening of 2026-11-21 a decision card asked "Tell whoever changes a resource through the API that a deploy will
undo it?". It offered three answers. "Tell them, and list what is undone" read: "The API's answer says the next deploy
will undo the change, and each deploy lists what it undid. No deploy is ever blocked: I drop my idea of a pipeline
that may stop itself." "Also let a pipeline stop itself" read: "The same, plus a pipeline may choose to stop when its
deploy would undo a change made through the API. Off unless a team turns it on." On 2026-11-22 you chose "Tell them
nothing", which read: "A deploy undoes the change silently and nothing lists it. Cheapest to build. On-call learns a
pull request was needed only when the change is gone." I recommended "Tell them, and list what is undone", and you
chose "Tell them nothing".

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "Tell them nothing", the option you chose on the card | The answer to a change made through the API says nothing about a later deploy undoing it. That holds for the answer to a PATCH, for the last line of `cohesion set`, which was to read "The next deploy of orders will undo this.", for the `whatIf` of a PATCH and for an action marked as patching spec | §5.2, §6.1, §11.1 |
| "A deploy undoes the change silently and nothing lists it." | Nothing lists such a change. A resource carries no `metadata.overrides`. The GET of an application has no count of overridden resources and no list of resources deleted through the API. `what-if` and what `cohesion deploy` prints have no heading `Overrides undone`, and a deploy's operation has no `overridesUndone`. Each of these was my proposal, and none is built | §4.2, §5.2, §5.3, §6.1, §7.5 |
| Your choice of that option over "Also let a pipeline stop itself" | No gate for pipelines. `cohesion deploy --fail-on-overrides` is not built: the card offered a pipeline that stops itself only in the option "Also let a pipeline stop itself" | §6.1, §11.1 |
| "Cheapest to build. On-call learns a pull request was needed only when the change is gone." | Nothing more. It is the card's own account of what the answer saves and what it costs, and the next paragraph says the same at more length | §0 point 13, §14 |

**What the answer costs, and what it saves.** On-call learns that a pull request was needed only when the change is
gone, as the card said. A deployer sees a line in `what-if` that the pull request did not write, and nothing says
where it came from (that the line is printed is **[proposed]**, below). What protects a change made through the API
from a deploy is now the hold alone (decision 35), beside what was always true: a lock or a grant made through the API
is not spec, and a type may mark a field as not patchable. In exchange the RM computes no list and keeps no operation
for the sake of one, the CLI has no gate, and the answers of the API are simpler.

**What follows from the answer.** A tap answers what its card asked. The four points below are my consequences, by my
reading, and not in your words. The first is **[proposed]**: it is what remains of the proposed `what-if` layout of
decision 36.

1. `what-if` and a deploy still say what the deploy does to each resource. `what-if` compares the new document with
   what is stored now, and for spec that is each resource's spec as it is, a change made through the API included. So
   a deploy that resets such a change shows the reset as one more line under `Changes from code`, with what applying
   it costs and with no mark, no author and no time. The deploy's operation names in its steps each resource the
   deploy changed, as before (§6.1, §7.5).
2. A declared resource that someone deleted through the API is created again by the deploy, as before, and is listed
   as a creation under `Changes from code`. The notice `Will be created again`, which named who deleted it and when,
   is gone.
3. The operation of a PATCH no longer carries `changes`, the paths it changed with their previous values, and no
   operation of a PATCH or of a DELETE is kept until the next deploy for the sake of a list. Who sent a PATCH, to
   which resource and when, stays in the operation log as for every operation, for as long as that operation is kept
   (§5.3). The price: an audit can say who changed a resource and when, and not what the value was before. Whether a
   PATCH's operation should keep what it changed is a new question at the end of §15.
4. "Override" stays a word of this document, with its meaning: a difference between a resource's spec and the last
   deployed document of its application. The RM does not compute, store, count, list or report overrides. Whoever may
   read both can compare them: the GET of the last deployed document and the GET of the resource (§5.2, §6.1).

The first point has another reading, and the choice between the two is still yours: `what-if` compares the new
document with the last deployed document only and is silent about a reset. Its price: `what-if` prints nothing for a
resource that the deploy then restarts, while the deploy's operation still names that resource as changed.

The card asked about a change that a deploy undoes. It did not ask about the change that a deploy cannot undo. For a
field its type marks one-way, the answer to a PATCH still ends with "The next deploy of orders cannot undo this.
Change the code to 100Gi." (**[proposed]**, as it was; §6.1), and that is now the only sentence about a deploy in a
PATCH's answer. Decision 39 proposed the environment's own document as one more document under the same rule, and by
my reading the same rule now includes saying nothing (§6.1). The rest of decision 36 stays **[proposed]** until you
answer it. Its parts are: the first point above, with who is shown the value a resource has now; that a deploy which
resets a change passes the same gates as any other change; that deploying the same document again undoes every
override; what the answer to a PATCH says about its cost and, for a one-way field, about the next deploy; `lastDeploy`
on a resource (§4.2); the lease per application with serial deploys, and `Superseded` for a step that a newer
generation overtook; all-or-nothing admission; and that no deploy is rolled back automatically.

**Your answer of 2026-11-22 on the nine decisions "Before sign-off" (decisions 1 to 9).** §15 lists nine decisions
under "Before sign-off", and the rest of this document stands on them. That day you sent me a message about
IdentityHub's data layer, which the next block quotes, and it turned around the two of the nine that are about the
store. A decision card then asked "Approve v2 now, with your database package replacing the hidden store?". It
offered three answers. "Approve all nine as written" read: "The hidden store stays the design, with its generated
program and its Store block. Your package becomes a second way to place the store." "Wait for the rewrite" read:
"Nothing is decided today. I rewrite the store part first, and you approve all nine together afterwards." You chose
"Approve seven, rewrite the store part", which read: "Seven foundations are decided today. I rewrite the IdentityHub
and database part on your package and bring the two changed foundations back to you."

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "Approve seven, rewrite the store part", the option you chose on the card | Rows 1 to 7 of "Before sign-off" are decided as their rows in §15 are written: v2 as the direction, which releases the removal inventory; the ephemeral system mode that deploys the RM; one RM per environment; grouping and permissions in the B2 shape, shipped at depth 0 first; one namespace or network per application; one stock RM image per platform; and a thin AOT REST client for the drivers inside the RM | §15, with §9, §10, §7.6 and §7.9 |
| "Seven foundations are decided today." | Nothing more. It is the same seven rows, in the card's words | §15 |
| "I rewrite the IdentityHub and database part on your package and bring the two changed foundations back to you." | Rows 8 and 9 were not approved by this card: where the store's process settings live, and that a framework-owned tier entry runs through a program the SDK generates. §8 is rewritten on your package, and the two rows came back in §15 in a smaller form. Row 8 you decided in that form later that day (the block on where the private database's settings are written, below in this section), and row 9 on 2026-11-23, in two answers (the block on who builds the private database's program and the block on which host that program is built on, both below in this section) | §8, §15 |

**What follows from the answer.** A tap answers what its card asked. The four points below are my consequences, by my
reading, and not in your words.

1. The seven rows are decided as §15 writes them, each with the cost that its row or its section states. This
   revision changes nothing in them.
2. Approving rows 1 and 4, the direction and the grouping with its permissions, does not answer decisions 36 or 39,
   as §15 said before you answered. Those two are what the RM stores and says about a deploy, and what "its default"
   means. Row 1 releases the removal inventory. Two things in the removal's commits waited all the same, while row 9
   was back with you: the line of `resource-areas.md` that row 9 rewrites, and the two tier items of
   `build-system.md`, which are how the SDK generates the program that row 9 is about (§12.2). They wait no longer:
   you decided row 9 on 2026-11-23 (the block on who builds the private database's program, below in this section).
3. The card's question said "replacing the hidden store". The option you chose did not decide whether your package
   replaces the hidden store or stands beside it: it sent the store part back to be rewritten. You then asked that
   question yourself, and the next block has your answer.
4. With this answer rows 8 and 9 were approved in no form. Their smaller form in §15 is mine. It covers a hub's
   private database only, because your second answer kept that form as the default. Row 8 you decided in that form
   later that day (the block on where the private database's settings are written, below in this section), and row 9
   on 2026-11-23, in two answers (the block on who builds the private database's program and the block on which host
   that program is built on, both below in this section).

**Your direction of 2026-11-22 on IdentityHub's data layer, and your answer on having both forms (decision 46).** The
message that came before the card above was about more than the store. This is its part on the data layer:

> Also not sure if you can read the context from another thread called "[cohesion - resources] Design cross-resource
> Web and Data dependencies", but was working through how to deploy upstream dependent services privately. What I came
> up with one composable packages. For example, IdentityHub will need a data layer. I want to make the data layer
> swappable via a IIdentityHubStore interface. One data layer may have no schema while the other may have one.
> Originally I was trying to figure out how you can hide the data layer, but realized that was the wrong approach.
> What I expect now is a database package to be built for the IdentityHub store.
>
> End result is something like this
>
> ```
> /IdentityHub
> /IdentityHubDatabase // Runs builder.AddSql(engine => engine.AddIdentityHubDatabase())
> /IdentityHubAppHost  // Allows the users to run builder.Database.Add( /* adds the identity hub database */)
> /
> ```

The thread your message names holds a separate design, of cross-resource Web and data dependencies. This document
calls it the store design document and takes the store's shape from it. After the card above you asked:

> Could we not use both a hidden mechanism and the design I proposed?

A second decision card put that to you: "Use both a hidden database and your declared database package for
IdentityHub?". It offered three answers. "Both, hidden for local runs only" read: "The private database exists only
when the application runs in-process on a developer machine. Every deployed environment must declare a database
project." "Declared only" read: "Every IdentityHub needs a database project, as you sketched. The hidden form stays
only inside the ResourceManager, which cannot declare its own database." You chose "Both, hidden by default", which
read: "A hub with no database declared gets a private one built from your package. Declaring a database replaces it.
Upgrade, backup and restore are tested on two paths."

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "I want to make the data layer swappable via a IIdentityHubStore interface." | Your direction. The hub reads and writes its data through `IIdentityHubStore`, the interface that is already merged in the IdentityHub area's root, and another data layer implements the interface in the hub's own program. Mine and **[proposed]**: `UseSqlDatabase(...)` is the verb that registers the SQL implementation of it (point 11 below). The AppHost has no word yet for a hub that brings its own store, so such a hub still gets a private database laid out: an open question of §15, with no spelling proposed | §8.3, §8.4 |
| "One data layer may have no schema while the other may have one." | By my reading: a data layer says for itself whether it has a schema to apply, so nothing may assume that every store has one. The SQL data layer has one, declared once in the hub's database package. Whether a store's setup and the hub's check at start are required of every data layer is an open point in the store design document, and this document does not settle it | §8 |
| "Originally I was trying to figure out how you can hide the data layer, but realized that was the wrong approach." | Your direction, and it turned §8 around. Until this revision the hidden store was the only form, and §8.9 answered "No" to a Database resource for the hub. By your answer on the second card the hidden form stays, as the default, and is no longer the only one | §8.9 |
| "What I expect now is a database package to be built for the IdentityHub store." | Your direction. The hub's SQL schema is declared once, in a package of the IdentityHub area, and it reaches a database through an extension that the database's program calls. The package's name, `Assimalign.Cohesion.IdentityHub.Sql.Schema`, is the store design document's advisory name and is **[proposed]** | §8.1, §12.1 |
| `/IdentityHub`, the first line of your sketch | By my reading: nothing new. It is the hub's own project, as §8 had it: a Program.cs on `Sdk.IdentityHub` that sees no Database type | §8.3 |
| `/IdentityHubDatabase // Runs builder.AddSql(engine => engine.AddIdentityHubDatabase())`, the second line | A Database project that the developer writes, whose program calls the hub's package. That was my reading: the sketch does not say who writes its folders, and its third line says "Allows the users to run", so it can also be read as programs that Cohesion ships. You decided it on 2026-11-22 (decision card, "Developer writes it"; the block on who writes the database project, below in this section). The spelling of the line stays **[proposed]**, but for what the end of this row says of the database's name. **The one correction** is the engine's name: `AddSql` has one overload, which takes it, so your line cannot be written without one. The database's name is not forced in the same way. A SQL database holds one schema, whose name is the database's, so the database has a name, but the extension is new and could supply it. Until 2026-11-23 this document took the name as an argument, the store design document's proposed spelling. On that day you decided that the developer's line passes no database name, as in your sketch (decision card, "The hub's package supplies it"; the block on who supplies the database's name, below in this section). The line as this document writes it is `builder.AddSql("main", engine => engine.AddIdentityHubDatabase());`. The extension's name and the engine's name in it stay **[proposed]** | §8.3 |
| `/IdentityHubAppHost  // Allows the users to run builder.Database.Add( /* adds the identity hub database */)`, the third line | By my reading, **[proposed]**: the AppHost declares that database as a resource of its own, on the surface you chose on 2026-11-18: `app.Database.Add<Projects.BookStore_Identity_Database>("identity-db", new() { … })`, with the database project as the verb's type argument (a `Project` member until 2026-11-23). What your line leaves out is how the hub is told which database is its own. That is one member of the hub's declaration, `Store = new() { Database = identityDb }`, **[proposed]** | §8.5, §11.4 |
| "Could we not use both a hidden mechanism and the design I proposed?" | Nothing by itself. It is the question that the second card put to you with three answers | §15, row 46 |
| "Both, hidden by default", the option you chose on the card | The part of decision 46 that this card decided: both forms exist, and the hidden one is the default. Three later cards of that day decided three more parts (the blocks on who writes the database project, on a restore and on when a hub's form is fixed, below in this section), and a card of 2026-11-23 decided a fifth (the block on who supplies the database's name, below in this section) | §8, §15 |
| "A hub with no database declared gets a private one built from your package." | A hub whose declaration names no database gets a private database. By my reading it is the store tier §8 already had. Its `Store` block is row 8 of §15 in its smaller form, which you decided later that day (the block on where the private database's settings are written, below in this section). That the SDK builds its program at publish is row 9, which you decided on 2026-11-23 in two answers (the block on who builds the private database's program and the block on which host that program is built on, both below in this section). By my reading the card's words "built from your package" mean that only the schema comes from the package. That the private database runs no Database program follows from your answer on the host: the hub's own small engine host runs it and calls the package's extension (§8.9) | §8.1, §8.9 |
| "Declaring a database replaces it." | A hub whose declaration names a database has no private database: no store tier and no store volume, and nothing runs a generated program for it. Whether publishing such a hub still builds that program's image is an open question of §15, raised on 2026-11-23. By my reading this holds for a hub that has not been deployed yet. That the choice is locked at the hub's first deploy you decided later that day (decision card, "Yes, locked at first deploy"; the block on when a hub's form is fixed, below in this section). With that answer the first version has no move between the two forms. Mine and **[proposed]** around it: the lock holds as soon as the hub's database is up with identity's schema in it, the refusal's code is `PlacementImmutable`, and a hub that names a database cannot name another one either | §8.2, §8.11 |
| "Upgrade, backup and restore are tested on two paths." | Nothing more. It is the card's own account of what the answer costs, and you accepted it with the answer | §0 point 23, §13, §14 |

**What follows from your direction and from the answer.** A tap answers what its card asked, and your message gave a
direction and a sketch. The eleven points below are my consequences, by my reading, and not in your words. Each is
**[proposed]** but for what a later answer of yours decided in it. Row 46 of §15 puts them to you, but for the
sixth, which is row 47: you decided it on 2026-11-23, in the narrower words of a ninth card (the block on the order
in which the RM brings resources up, below in this section). Three readings under them needed a plain yes or no from
you first: who writes the program of a declared database (the table above, and point 10), when a hub's form is fixed
(point 4), and what stands in for a restore of a declared database (point 8). You answered all three on 2026-11-22
(the three blocks on those readings, below in this section).

1. **One package, three placements.** The hub's SQL schema is declared once, in the package. `embedded` and
   `dedicated` are the two placements of the private database, as before. `shared` is a declared database. In all
   three the same extension declares the database, and the SQL engine applies the schema while it builds (§8.4).
   §8.7 draws the three placements.
2. **The private database keeps its mechanism, with one change.** The store tier, its generated two-line program,
   the `Store` block, the tier's credential, the rules of §8.11 and the hub's Sensitive actions stay. What changes
   is where the schema comes from: the hub's store service calls the package's extension (§8.1, §8.9). Where the
   durability, the memory, the size and the disk of the private database are written, in the `Store` block, you
   decided on 2026-11-22 (the block on where the private database's settings are written, below in this section).
   That the SDK builds the program at publish you decided on 2026-11-23 (the block on who builds the private
   database's program, below in this section). Which host it is built on you decided the same day: the hub's own
   small host (the block on which host that program is built on, below in this section). That it is the generated
   two-line program was my reading. Since that answer I count it as chosen with it, because my two answers showed
   you that program before you chose.
3. **A declared database is chosen in the AppHost and nowhere else,** by naming it in the hub's `Store` block. Every
   other member of that block is then refused on its line, because it would set nothing. The disk, the size, the
   backup policy and the hatch belong on the database's own declaration (§8.5, §11.4).
4. **The placement is still decided once, at the hub's first deploy.** A hub that names a database is `shared`, with
   the source `AppHost`. The environment's rule for stateful tiers is not asked, because no stateful tier is created
   (§8.2). The choice is fixed in that same deploy, as soon as the hub's database is up with identity's schema in
   it, which is before any user exists. Nothing moves the data between the two forms in the first version (§8.11;
   §0, point 23). That the choice between the two forms is locked at the first deploy you decided on 2026-11-22 (the
   block on when a hub's form is fixed, below in this section). The moment inside that deploy and the refusal's code
   stay mine.
5. **With a declared database the hub's provider plans the web tier only.** The hub reads the database's
   `connectionSecret` output through a reference, as every consumer of a database does. To the hub's program a
   declared database looks like a dedicated one (§8, decision 46).
6. **The RM creates or updates a resource once what it reads is Ready,** inside one application. Until this revision
   the document promised that wait only between the tiers of one composite. This is decision 47 (§6.2). You decided
   it on 2026-11-23 in those words, which are the ninth card's (decision card, "References set the order"; the block
   on the order in which the RM brings resources up, below in this section). As I first wrote this point it said
   "after the resources it references", which is wider. Whether a reference that only names the resource it acts on
   orders anything was not decided then. You answered it on 2026-11-24: "Yes it should wait" (the block on your
   message of that day, below in this section).
7. **Each hub replica checks at start that the database carries a schema it can serve against,** and reports
   `SchemaCurrent=False` with the reason `DatabaseSchemaMismatch` instead of serving. Whether that check is required
   is an open point in the store design document (§8, decision 46).
8. **The hub's three store actions act on a private database only.** `restore`, `rollback-store` and
   `approve-schema-change` are refused with `StoreNotOwned` on a hub that names a database. No decided rule about
   roles changes (§7.1, §10.6). That the first version ships a declared database without a restore through the RM
   you decided on 2026-11-22 (the block on a declared database without a restore, below in this section). The
   refusal and its code stay mine.
9. **The RM itself always uses the private form,** for its own store and for the IdentityHub that is built into it.
   An AppHost deploys through the RM, so the RM cannot run on a database that an AppHost declares (§8.12).
10. **BookStore's identity AppHost declares its database,** so the example shows the three projects that I read in
    your sketch: the hub, its database project and the AppHost. That the developer writes the database project you
    decided on 2026-11-22 (the block on who writes the database project, below in this section). That BookStore
    takes the declared form and not the default is my choice for the example, and not your decision. Its price is
    the four prerequisites of §13 and no restore of identity's data through the RM. A hub with nothing declared is
    shown first in §8.5, as the default, and in the surface's spellings program.
11. **`UseSqlDatabase(...)` is the hub's verb for the SQL data layer.** It registers the SQL implementation of
    `IIdentityHubStore`. The verb is this design's: `IdentityHub.Hosting` has no store verb on main yet (§8.3).

What neither your message nor the card said stays open, and the open questions of §15 list it: a move between the
two forms in a later version; an AppHost word for a hub that brings its own store; where the durability and the
buffer pool of a declared database are written; a hub and its database in two applications; what a Database role may
do about restore and schema approval; who may connect to a declared database's port; what `BackupBeforeUpgrade` does
on a database; how a Database project gets the hub's package; and what a connection secret holds. One more was on
this list until 2026-11-23: how the hub and the database's program agree on the database's name. You decided that
day who supplies it (the block on who supplies the database's name, below in this section). What stays open of the
name is its value and how a hub is told another one (§15, open questions).

**Your answer of 2026-11-22 on who writes the database project.** A third card asked:

> Have your developer write the IdentityHub database project, or have Cohesion ship it?

You chose "Developer writes it", and the card said of that answer:

> Each application has a Database project whose one line calls the hub's package, as BookStore now shows, so a
> program your developer wrote holds identity's data.

The two answers you did not choose were "Cohesion ships it" and "Shipped, developer may replace it".

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "Developer writes it", the option you chose on the card | The first of the three readings under decision 46: the developer writes the project of a declared database. Both answers by which Cohesion ships a ready program for it were not chosen | §8.3, §15 |
| "Each application has a Database project whose one line calls the hub's package, as BookStore now shows," | An application that declares a database for its hub has a Database project, and that project's program calls the hub's package. By my reading the sentence speaks of an application that declares one: by your answer on the second card a hub with nothing declared still gets a private database, and such an application has no Database project. The words "as BookStore now shows" point at the example. It does not decide that BookStore takes the declared form, which stays my choice (point 10 above) | §8.1, §8.3, §8.5 |
| "so a program your developer wrote holds identity's data." | The cost you accepted with the answer: with a declared database the process that holds identity's data runs the developer's code | §0 point 23, §8.6 |

**What the answer leaves as it was.** The package's name and the spelling of the one line stay **[proposed]**, and
so does everything else under decision 46 that no card of yours said. The database's name as the line's argument was
on that list until 2026-11-23, when you decided that the line passes none (the block on who supplies the database's
name, below in this section). That the developer may add to the project, other databases and the engine's options,
is my consequence of the answer and **[proposed]** (§8.3). Two other readings still needed your yes or no: when a
hub's form is fixed, and what stands in for a restore of a declared database. The next block has your answer on the
restore, and the one after it your answer on when a hub's form is fixed.

**Your answer of 2026-11-22 on a declared database without a restore.** A fourth card asked:

> Ship a hub on a declared database before the ResourceManager can restore that database?

You chose "Yes, ship without it", and the card said of that answer:

> The declared form ships in the first version; a restore there is an export and import by hand, and a destructive
> schema change is approved in the database program.

The answer you did not choose was "No, wait for restore".

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "Yes, ship without it", the option you chose on the card | The third of the three readings under decision 46: a hub on a declared database ships before the RM can restore that database. The first version does not wait for the Database type to get a restore and a schema approval | §8.11, §8.13 point 9, §15 |
| "The declared form ships in the first version;" | A hub may name a declared database in the first version. By my reading the sentence does not say which phase of §13 builds it | §13 |
| "a restore there is an export and import by hand," | What stands in for a restore of identity's data on a declared database: an export and an import, run by a person and not by an action of the RM. By my reading: it is the export and import of the Database area (phase 4 of §13), no Sensitive action stands in front of it, and status records none of it | §8.13 point 9, §13 |
| "and a destructive schema change is approved in the database program." | What stands in for the hub's `approve-schema-change`: the approval is code in the developer's Database program, which a deploy carries. By my reading, **[proposed]**: it is the approved hash in the callback of the package's extension | §8.3, §8.11 |

**What this answer leaves as it was.** That the hub's `restore`, `rollback-store` and `approve-schema-change` are
refused on a hub that names a database, and the code `StoreNotOwned`, stay mine and **[proposed]**. So does what the
second set of tests runs in place of a restore (§13). Whether the Database type gets a `restore` and an
`approve-schema-change` of its own, and which role would hold them, stays an open question of §15: your answer says
that the first version does not wait for it, and not that it never comes. One reading still needed your yes or no
after that: when a hub's form is fixed. The next block has your answer.

**Your answer of 2026-11-22 on when a hub's form is fixed.** A fifth card asked:

> Lock a hub's choice of database at its first deploy?

You chose "Yes, locked at first deploy", and the card said of that answer:

> Once deployed, a hub cannot switch between the hidden and a declared database, even while empty or on a
> developer's machine. To switch, you delete the hub and deploy it again.

The two answers you did not choose were "No, switch while still empty" and "No, switch with its data".

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "Yes, locked at first deploy", the option you chose on the card | The second of the three readings under decision 46, and the last that was open: a hub's choice between its private database and a declared one is locked at the hub's first deploy. Both answers by which a deployed hub could still switch were not chosen | §8.2, §8.11, §15 |
| "Once deployed, a hub cannot switch between the hidden and a declared database," | The lock holds in both directions: a hub on its private database cannot be given a declared one, and a hub on a declared database cannot go back to a private one. By my reading, **[proposed]**: the words "Once deployed" mean the moment the hub's data is initialized, during its first deploy, and a first deploy that fails before that moment locks nothing (§8.2). The sentence speaks of the two forms. That a hub on a declared database cannot name another database either is my rule and not the card's | §8.2, §8.11 rule R2 |
| "even while empty or on a developer's machine." | No exception for a hub that holds no user yet, and none for the local environment. The answer "No, switch while still empty" was not chosen, so the RM needs no way to know that a store is empty | §8.13 point 6, §11.3 |
| "To switch, you delete the hub and deploy it again." | The way to change form, and in the first version the only one: delete the hub and deploy it again. By my reading, from rules this document already has: the hub that is created again is a new resource with a new uid, and in its new form it starts empty. The data of the old one stays where it was, in the orphaned volume of a private database (rule R8) or in the declared database, which is a resource of its own. Nothing carries it across but an export and import by hand | §6.1, §8.11 rule R8, §8.13 point 6 |

**What the lock leaves as it was.** The code `PlacementImmutable`, that admission is what refuses, and the moment
from which the lock holds stay mine and **[proposed]**. So do the refusal of another database for a hub that already
names one, and the 409 `ResourceInUse` on a delete of the database that a hub names (§8.11). The answer "No, switch
with its data" was not chosen, so the first version has no move between the two forms. Whether a later version gets
one, the `migrate-placement` action, stays an open question of §15. Three costs of the step that the card names are
mine to state (§8.13, point 6), and §15 asks about each. A hub that other applications read cannot be deleted while
their references stand, so a switch there starts with every one of those applications. Rule R8 does not say what
becomes of the orphaned volume of a private database when its hub comes back on a declared one. And on a developer's
machine the step is two runs, one without the hub and one with it in its other form, because a local run is a deploy
(§11.3). The R8 question stands there too, so the step that works for certain is still deleting `.cohesion/local/`.
With this answer none of the three readings is open. Row 46 of §15 still waits for your word on every name,
spelling, error code and rule that no card said.

**Your answer of 2026-11-22 on where the private database's settings are written (row 8).** A sixth card asked:

> Set the hidden database's settings in the AppHost or in Program.cs?

You chose "In the AppHost, on the hub", and the card said of that answer:

> Durability, memory, size and disk of the hidden database are written in the hub's Store block in the AppHost. A
> release of the hub's program never restarts the process that holds the data.

The answer you did not choose was "In the hub's Program.cs": "They are written in UseSqlDatabase in Program.cs, as
you first sketched. The process that holds identity's data then runs your program's code and restarts with every
release of it."

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "In the AppHost, on the hub", the option you chose on the card | Row 8 of §15 in its smaller form: the settings that the card names for a hub's private database are written in the hub's declaration in the AppHost, and not in Program.cs | §8.6, §15 |
| "Durability, memory, size and disk of the hidden database are written in the hub's Store block in the AppHost." | Four settings and their place. By my reading "memory" is the buffer pool, "size" is the tier's size and "disk" is its storage, so the four are the members `Durability`, `BufferPool`, `Size` and `Storage` of the `Store` block (§8.5). The sentence decides where they are written, and no spelling of a member. The backup policy and the store's hatch are in the same block by the same argument, which is mine: the card did not name them | §8.5, §8.6 |
| "A release of the hub's program never restarts the process that holds the data." | Less than it says, and the fault is the card's, which I wrote. The sentence holds only in the `dedicated` placement, where the private database has a process of its own, and there only for a release that changes nothing but the hub's own code: one that raises the Cohesion version, or changes a setting of the store, restarts that process too (§8.8). In the `embedded` placement the database is one more service in the hub's web process, so every release of the hub restarts the process that holds the data, wherever the settings are written (§8.1, point 3; §8.11, rules R1 and R4). I record it as the reason you were given, and not as a decision of yours or a rule that this design keeps | §8.1, §8.6, §8.8, §8.11 |

**What the answer on row 8 leaves as it was.** Every spelling of a member of the `Store` block, the variables
`COHESION_TIER_STORE_SETTING__*` and the type names stay **[proposed]**. So does my split of `UseSqlDatabase(...)`:
that the verb stays in Program.cs for what only the web process reads is mine, and the card said only where the
store's settings are written (§8.6). Row 9 of §15, who builds the private database's program, this answer left open,
and you decided it the next day, in two answers (the block on who builds the private database's program and the
block on which host that program is built on, both below in this section). Which placement an environment gives a
hub stays **[proposed]** (§8.2). Where the durability and the buffer pool of a declared database are written stays
an open question of §15: the card spoke of the hidden database only. The sentence about restarts holds only where a
private database gets a process of its own, which is what the `statefulTiers` lines of BookStore's staging and prod
give a hub that names no database, and there only for a release that changes nothing but the hub's own code (§8.6).
It is false where the database runs inside the hub's process, which is what BookStore's local line gives such a hub
and what every unmanaged run does (§8.2). BookStore's own hub names a database, so it reads none of those lines.
Where the database is embedded, the hub's program and the database restart together whichever answer is chosen, so
in no placement does the other answer avoid a restart that this one causes. What my mistake changes is how much the
answer buys: on restarts, nothing where the database is embedded. If that sentence was your reason, it still holds
for a release of the hub's own code where the store has a process of its own.

**Your answer of 2026-11-23 on who builds the private database's program (row 9).** A seventh card asked:

> Choose who builds the hidden database's program when it runs on its own

You chose "SDK builds it at publish", and the card said of that answer:

> Publishing a hub also builds a small program and a second image for its hidden database, with no application code
> in it. Cost: new SDK build machinery and a rewritten rule on generated entry points.

The two answers you did not choose were "Cohesion ships one stock image": "Cohesion publishes one image per release,
and publishing a hub builds nothing extra. Cost: an image pipeline Cohesion lacks, and the SDK build is still needed
where its registry cannot be reached."; and "Never in a process of its own": "The hidden database runs only inside
the hub's process: one replica, restarts on every hub release, and by my rule only where the environment has no
isolation. Other hubs declare a database." The last one left something out: rule R4 of §8.11 also allows the
embedded placement where the AppHost pins it with an explicit acknowledgement. You did not choose that answer, so
nothing follows from the omission.

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "SDK builds it at publish", the option you chose on the card | Row 9 of §15 in its smaller form: the SDK builds the program that a hub's private database runs where it has a process of its own, and it builds it when the developer publishes the hub. A publish does not know the placement, which the environment decides at the hub's first deploy (§8.2), so the image is built also where the database is then embedded and never runs. You did not choose that Cohesion ships that program as an image, nor that the private database runs only inside the hub's process | §8.9, §15 |
| "Publishing a hub also builds a small program and a second image for its hidden database, with no application code in it." | What is built and when: a program and a second container image, at publish, with no consumer code in them. By my reading the small program is the generated one of §8.9. The sentence decides no name: not the item `CohesionTierEntry`, the target `CohesionPublishTiers`, the entry `RunStoreAsync`, the repository suffix `-store` or the file `cohesion.artifacts.json`. It does not say which host that program runs, which is the second question of row 9 and which you decided later that day (the block on which host that program is built on, below in this section) | §8.9 |
| "Cost: new SDK build machinery and a rewritten rule on generated entry points." | The two costs you accepted with the answer. The machinery is §8.13, point 3. The rule is the sentence of `resource-areas.md` that calls a resource's content "not a generated entry point or a framework-owned apphost": it is rewritten, and two tier items are added to `build-system.md`. Both waited for this row and wait no longer. The wording of the rewrite is mine. The card's sentence names less than this document attaches to the answer: a second image for each application and a smoke consumer that publishes a tier artifact (§12.3) are mine to add | §8.13, §12.2, §12.3 |

**What the answer on row 9 leaves as it was.** One part of row 9 this answer did not reach: which host that program
is built on. You decided it later the same day, and it is the hub's own small host (the block on which host that
program is built on, below in this section). Every name in §8.9 stays **[proposed]**, with the steps of the build,
the fingerprint and the labels. Whether a later version has Cohesion publish one stock image, with the SDK build as
the fallback where its registry cannot be reached, is not decided: you did not choose it on this card, and the card
did not ask about a later version. The card spoke of a hub's hidden database, so it says nothing of a private tier
of another resource type. And the answer showed a gap that is mine. The SDK's target runs after each publish of the
hub's project, and that project does not see what its AppHost declares. So as §8.9 is written, a hub whose AppHost
names a database, as BookStore's does, still builds and pushes an image that nothing deploys. The AppHost's own
`deploy` runs that publish (§11.1) and has the document, so it could leave the tier out, and that is not designed.
§8.9 said until this record that such a hub publishes one image, which nothing in the mechanism gives. §15 asks
about it.

**Your answer of 2026-11-23 on which host that program is built on (row 9, its second question).** An eighth card
asked:

> Choose which host the hidden database's own process runs on

Its first option was "IdentityHub's own small host", and the card said of it:

> The same small service runs inside the hub or on its own; on its own it adds a TLS listener, a credential check
> and a health port. Cost: a second host, with its own readiness check and backup.

The other option was "The Database area's host": "On its own it runs as a Database program, like a declared
database; inside the hub it stays the small service. Cost: two forms of it to build and test, settings to map, and
two more assemblies." You did not tap the card. You asked two questions first: "Can you explain option A a little
more. Not sure I fully understand" and "Can you explain what this would look like `return await
IdentityHubTiers.RunStoreAsync(args);` and where this is defined in our current examples we've been using". After my
two answers you wrote:

> Oh I understand now. In that case let's go with Option A.

No option on the card carried a letter. You named the first one "option A" in your first question, my answers used
your word for it, and I closed the card on that option.

| Your sentence, or a sentence you chose with | What it decided | Where |
| --- | --- | --- |
| "Oh I understand now. In that case let's go with Option A." | The second question of row 9 of §15, and with it the row whole: where a hub's private database runs in a process of its own, the program the SDK builds runs a small host of IdentityHub's own, and not the Database area's host that a declared database runs on. With rows 1 to 8, all nine rows of "Before sign-off" are decided | §8.4, §8.9, §15 |
| The card: "The same small service runs inside the hub or on its own; on its own it adds a TLS listener, a credential check and a health port." | What that host is: the service that runs the engine inside the hub's process, where the database is embedded, is the same one that runs in a process of its own, and there it adds a TLS listener, a credential check and a health port. The sentence names no type | §8.4 |
| The card: "Cost: a second host, with its own readiness check and backup." | The cost you accepted: two hosts serve a database over the network, this one and the Database area's, and each has its own readiness check and its own backup to build and to test | §8.9, §8.13 |
| My two answers, before you chose. The first: "The program the SDK builds is one call" and "That host does four things: starts the same class, opens a TLS port the hub connects to, checks a shared secret so only the hub gets in, and answers a health port so the platform knows when it is ready. It uses the Database engine library, but never `DatabaseApplication` or `Database.Hosting`." The second, of the entry that the program calls: "It would live in `Assimalign.Cohesion.IdentityHub.Hosting` in the cohesion repo" | The shape you had in front of you when you chose, which I count as chosen with the option: the SDK's program is one call into an entry that `IdentityHub.Hosting` owns, and the host that the entry starts uses the Database engine and not the Database area's hosting module. That is my count and not your words. I do not count the shared secret: the card said "a credential check", and how the check is made stays **[proposed]**. Until this answer, that the seventh card's "small program" is this generated one was my reading | §8.4, §8.9 |
| My two answers, before you chose: "The names in both snippets are mine and still proposed." and "All names are mine and still proposed." | No name. `IdentityHubTiers`, `RunStoreAsync`, `IdentityStoreHost`, `IdentityStoreService`, `CohesionTierEntry` and the suffix `-store` stay **[proposed]** | §8.4, §8.9 |

**What the answer on the host leaves as it was.** Every name stays **[proposed]**, with the steps of the build, the
fingerprint and its labels, and the wording of the rewritten rule of `resource-areas.md`. So does the way the
credential is checked: the card said "a credential check", my first answer said "checks a shared secret", and that
mechanism is mine. So do the routes of the health port and the commands that the store's program takes beside
serving: §8.4 lists `backup`, `export`, `import` and `verify`, the card said "backup", and my first answer named
backup, export and import as work this host brings, with the tag [Likely]. The answer does not reach the open
question of §15 on a publish that builds an image nothing deploys, nor a later version in which Cohesion publishes
one stock image, nor a private tier of another resource type. The card gave as part of its reason: "It is closer
than I wrote: I had overstated two costs of the Database host, and the document now says so." My first answer said:
"It is a close call. B's host already has the readiness check, and A's has to be written." The status block and
§8.9's table record that correction. You chose with both in front of you.

**Your answer of 2026-11-23 on the order in which the RM brings resources up (decision 47).** A ninth card asked:

> Choose how the RM orders a program and the database it reads

You chose its first option, "References set the order", and the card said of it:

> In one application the RM creates or updates a resource once what it reads is Ready. Across applications your
> pipeline orders them. Cost: while a resource is not Ready, no change reaches its readers.

The two answers you did not choose were "The developer writes each wait": "A reference orders nothing. The AppHost
names each wait, as Aspire's WaitFor does, also where nothing is read. Cost: a new member, and a wait nobody wrote
starts a program before its database."; and "No wait between resources": "The RM orders no declared resources, as
Kubernetes orders no two Deployments. A hub's own tiers still wait. Cost: a program can start before its database,
and one that keeps exiting fails the deploy." The card gave as its reason for the first option: "A reference already
says what a resource reads, and Bicep orders by it too, so no one must remember a second line. Not designed: how
long a wait lasts, how it ends, and a wait where nothing is read."

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "References set the order", the option you chose on the card | Decision 47: the order in which the RM brings up the resources of one application comes from what each resource reads. No developer writes a wait for what a resource reads, and the answer adds no member to the sections surface. You did not choose that the developer writes each wait, nor that nothing waits between declared resources | §6.2, §15 |
| "In one application the RM creates or updates a resource once what it reads is Ready." | The rule inside one application, for a first deploy and for every later one: the RM creates a resource only once what it reads is Ready, and it brings a change to a resource only once what it reads is Ready. The card's question named "a program and the database it reads". In this document that is `orders-api` with `orders-db`, and by my reading also a hub with a database that its own application declares for it. What else counts as a read the sentence does not say. By my reading a resource reads another where it takes a value from one of its outputs for its own program or settings, such as a connection secret or a URL. The sentence names no condition: `DependenciesReady` and its reasons stay **[proposed]** | §6.2, §8.8 |
| "Across applications your pipeline orders them." | The RM orders nothing between two applications. Where an order is needed, whoever runs the pipelines gives it. Around that sentence the design is mine: admission requires the other application's resource to exist, and a reader whose other resource is not Ready reports that and is not held back | §6.2, §8.10 |
| "Cost: while a resource is not Ready, no change reaches its readers." | The cost you accepted with the answer: a resource that does not become Ready holds back every resource of its application that reads it, at a first deploy and at every later one. That the cost stops at the application's edge is my reading of the card's second sentence. In this document's example: while `orders-db` is not Ready, a new image of `orders-api` is not rolled out | §6.2, §15 |
| The card's reason: "Not designed: how long a wait lasts, how it ends, and a wait where nothing is read." | Nothing. It names three things that this document does not design, and you chose with that sentence in front of you. All three are open questions of §15 | §6.2, §15 |

**What the answer on the order leaves as it was.** The card's sentence said "what it reads". Its label, "References
set the order", and its reason, "A reference already says what a resource reads", use the wider word, and nothing on
the card said that the two differ. Until then this document said "every resource it references". I wrote the
sentence in the narrower words on purpose, so that a tap would not decide the case of a reference that only names
the resource it acts on. After your tap, and not before it, I told you only that it does not settle whether a
network policy waits for the program it names. Such references are an exposure's `Target`, an egress rule's `From`,
and the `AppliesTo` of a network policy and of a disruption budget. None of them hands anything to a program. The
driver still resolves each to the selector that the named resource reports under `status.outputs.platform` (§10.5),
so by the plain test of taking an output they would count as reads, and the policy would come after the program. So
I counted that case as not decided in either direction, and §15 asked until 2026-11-24, when you answered that it
waits (the block on your message of that day, below). By the card's words a read that a program can run without
orders as any other read does: `messages` and `config` read `logs.Url` for telemetry, so they wait for `logs`. An
exemption for such a read is not designed, and §15 asks whether you want one. Mine and **[proposed]** stay the
condition `DependenciesReady` and its reasons, that a parameter or a secret of the environment delays nothing, and
that admission refuses resources of one application that read each other in a circle. The wait inside a composite
stays as §8.8 has it. The card's sentence on it, "A hub's own tiers still wait.", stood under an option you did not
choose, and nothing in your answer changes that wait. The answer decides no name.

**Your answer of 2026-11-23 on who supplies the database's name (part of decision 46).** A tenth card asked:

> Choose who supplies the IdentityHub database's name inside the database engine

You chose its first option, "The hub's package supplies it", and the card said of it:

> The developer's line passes no database name, as in your sketch. The engine's name is not part of this choice. The
> hub connects to the name its package fixes. Cost: the program does not show it.

The answer you did not choose was "The developer's line states it": "The line passes the database's name, as the
document has it now. Gain: the program shows it. Cost: only the name the hub connects to works, and a wrong one
shows only when the hub fails to serve." The card gave as its reason for the first option: "Either way the hub
connects to one fixed name, so typing it adds no choice and one way to fail. Not designed in either: telling a hub
another name, as two hubs' databases in one engine would need."

| Your sentence | What it decided | Where |
| --- | --- | --- |
| "The hub's package supplies it", the option you chose on the card | One more part of decision 46: the name of the hub's database inside the engine comes from the hub's package and not from the developer's line. You did not choose that the line states it, which is how this document wrote the line until then | §8.3, §15 |
| "The developer's line passes no database name, as in your sketch." | The one line of a declared database's program calls the package's extension with no database name: `builder.AddSql("main", engine => engine.AddIdentityHubDatabase());`. Your sketch of 2026-11-22 wrote the extension's call that way, `engine.AddIdentityHubDatabase()`, with no argument. The engine's name in the line above is not from your sketch (the next row). The extension's own name stays **[proposed]**. That the hub's own callers of the extension pass no name either is my consequence: the card spoke of the developer's line | §8.3, §8.4 |
| "The engine's name is not part of this choice." | Nothing. `AddSql` on main takes the engine's name, so the line has one, here `main`, and it stays **[proposed]** as it was | §8.3 |
| "The hub connects to the name its package fixes." | The package fixes one name, the extension declares the database under it, and the hub connects to that name. The sentence does not decide the name's value: `identity` is mine and **[proposed]**. Where the package keeps the name, so that the extension and the hub's SQL data layer read the same one, is mine too | §8.4, §8.10 |
| "Cost: the program does not show it." | The cost you accepted with the answer: whoever reads the database's program does not see the name of the database that it holds | §8.3 |
| The card's reason: "Not designed in either: telling a hub another name, as two hubs' databases in one engine would need." | Nothing. It names what neither answer designs, and you chose with that sentence in front of you. An engine refuses a second database of a name it already declares, so the databases of two hubs do not fit in one engine until a hub can be told another name. It is an open question of §15 | §8.3, §15 |

**What the answer on the database's name leaves as it was.** Every name stays **[proposed]**: the package's, the
extension's, the engine's, and the value of the database's name. The overload of the extension with a callback is
not in the card and stays **[proposed]**. Who opens the SQL port of a declared database's program was not decided
then, and nothing designed it (§8.3; §15, open questions): the card asked about the name only, and I wrote that gap
into this document before the card was posted. After your tap I told you that the name's value is still only my
proposal. Who opens the port you answered on 2026-11-24: the developer, in the program's code (the block on your
message of that day, below).

**Your message of 2026-11-24: five answers, two changes to the surface, and no decisions for now.** On 2026-11-23
you asked me to list the open points that remained. I answered that there were about 60 and listed the ten that I
had marked as blocking a first build or a first deploy. Your message of 2026-11-24 began: "Give me a list of all the
remaining 60 points. I will answer as many as I can." That list is the document that §15 links. Counted, it has 61
points, the ten included. The message went on: "As for the old ApplicationModel removal, I had a separate thread do
this." I record that sentence. On 2026-11-24 the main branch of `cohesion` on GitHub still ended on its commit of
2026-11-22 and still held `libraries/ApplicationModel`, and neither of its two open pull requests was the removal.
So that work was not on main that day, and I looked no further. §12 still lists what the removal takes out, and
carrying it out is that thread's work. The message then answered five of the ten points, asked a question back on
four, and said of the tenth that you were not sure what the question was. It ended:

> As a side note, defer any decisions. Let's not get ahead of ourselves before we even have at least a basic
> provisioning with the ResourceManager and AppHost.

So I post no decision card until the ResourceManager and an AppHost provision something. The one card that was still
open, on where size and placement come from (decision 19, open since 2026-11-18), is withdrawn. The open points stay
listed in §15, and none of them waits on you now. The answers below came in a message and on no card, so nothing
bounds them but your own words. I record them as your direction and quote them whole. You called the second one too
soon to answer, and I treat all five as open to your revision once something provisions. The table has six rows. The
fourth is not one of the five answers: it is your question back on decision 19, and it settles nothing yet.

| The question, as I put it to you | Your words | What they settle | What they leave open |
| --- | --- | --- | --- |
| Who opens the SQL port of a Database program that a developer wrote? | "The developer should open the port on the application side (within code). However, the reason I deferred was because I wasn't sure how the port mapping should work. The application code may bind to a port, but it doesn't mean it is exposed." | The program's own code opens the port. So of the four answers that §8.3 lists it is the first, and not the IdentityHub package and not the Database area's host | By your own words: how a port that a program binds is mapped, and whether it is exposed. Not designed. Mine and still open: what makes that server serve TLS and check a credential, and whether Cohesion refuses a managed program whose engine has no server (§8.3; §15) |
| Who may connect to a declared database's port? | "At the moment, it should be anyone. This question is to soon to answer. This should also apply for every resource. IF each deployment needs an egress and ingress by default, just allow all. However keep a pin in it to revisit later." | For now nothing narrows who connects, to a database or to any other resource, and where a platform needs a default rule for ingress and egress the rule allows all. You marked it as not final | The revisit, which is the pin (§15). By my reading "every resource" means every declared one: the hidden database of an IdentityHub stays reachable by its own IdentityHub only, which is a rule of that composite and not a default (§8.7). With the network open the credential check is the only door, and on main a server with nothing set admits every connection (§8.3) |
| What does a database's connection secret hold? | "The entire connection string." | The output `connectionSecret` holds a whole connection string, and not parts that a reader puts together | Its format, and whether it carries the database's name inside the engine (§8.10; §15). Mine: I would let it carry the name |
| Where do the CPU, the memory and the node selection of a workload come from? (decision 19) | "Are you referring to the volume size and node selection? If so, that should be defined in code." | Nothing yet. Your sentence is a question back and a condition ("If so"), and it names the volume size and node selection, where my question was the CPU, the memory and the node selection | What you meant. The two readings I see are mine. Numbers and node selection written in the AppHost. Or a word in code, a size or a class, that the environment's file maps to numbers and pools, which is what §7.10 has. I asked, and it is unanswered. A disk's size is in code either way. Decision 19 stays as it was, and its card is withdrawn |
| How long does a deploy wait for a resource that is not Ready, and how does the wait end? (decision 47) | "I think the wait should depend on the resource itself. This metadata should be provided to the ResourceManager from the provider itself at registration." | The wait depends on the resource, and its provider gives the RM that metadata at registration. By my reading that makes it the resource type's | What the metadata holds, a time, a condition or both, and what a step of the deploy does when the wait runs out. Not designed (§6.2). Also what "at registration" is in v2, which compiles providers into the RM and has no registration at run time (§7.1): by my reading it is what a provider declares in its attributes, **[proposed]**. Mine: I would fail the step and leave what is already deployed as it is |
| Does a declaration that only names a program wait for that program? A network policy, an exposure, an egress rule and a disruption budget do so (decision 47) | "Yes it should wait" | It waits (§6.2) | Nothing of the question. A consequence, which is mine: the program is up for a moment before its network policy exists, which fits "allow all" in the second row |

**The three other questions back and the tenth point, and what I answered.** The question back on size and placement
is the fourth row of the table above. None of my four answers was confirmed by you that morning, and each point
stayed in §15 as it was. In the afternoon you answered all four in the open-points document, and the passage on your
message of 16:03 UTC, below, has your words.

- "What do you mean by "hub's"? The ResourceManager, AppHost, or the one of the individual resources themselves."
  One IdentityHub resource. The question was how a developer's Database project gets the package that holds
  IdentityHub's schema, and my answer is an ordinary package reference at the Cohesion version. This document has
  written "hub" for an IdentityHub resource since 2026-11-22, and the word did not reach you. In what I address to
  you I write IdentityHub from now on. The passages written before today keep the short word, and it always means
  that one resource.
- "Need more context. Please explain more." The question was what to call the five portable types that run no
  program: exposure, gateway, egress gateway, egress rule and volume. Since your answer of 2026-11-19, "virtual"
  means a platform's own object, and these five are not that. My answer: keep them portable and call them fabric
  resources (the follow-up of decision 17). You confirmed it in the afternoon (below).
- "What is your recommendation?" The question was what `what-if` shows for a change that the deploy will undo, and
  how defaults behave under your deploy rule. My recommendation: `what-if` shows the reset as an ordinary line with
  no mark, and a default is never written into the stored document, so a new default arrives only with a new API
  version (the rest of decision 36, and decision 39). Both stayed **[proposed]** until your answer of the afternoon
  (below).
- "Not sure what the question is." The question was whether you want to review the names I made up for IdentityHub's
  database and for the roles. My answer: no, leave packages, members, error codes and role names to the code review
  of the implementation (decision 45, and the names of decision 46). They stay **[proposed]**, and since the
  afternoon you review them on the pull request of the implementation (below).

**Your two changes to the surface, in the same message.** You wrote:

> For AppHost switch to functional declaration for providers `app.<Provider>.Add("{name}", options => { });`

> Default Providers packages to the following root namespace `Assimalign.Cohesion.Fabric.Providers`. Probably should
> make this a rule as well.

| Your sentence | What it decides | What I added to make it whole, **[proposed]** |
| --- | --- | --- |
| The first | What follows the name in a provider's `Add` is a callback that receives the options | Every declaring verb takes the callback, `AddExposure`, `AddNetworkPolicy`, `AddRoleDefinition` and the others, and not `Add` alone. A map, a list, a tier, the hatch and a platform block are still written whole after `=`, as `new() { … }` or `[ … ]`. The verb creates the options, runs the callback once before it returns, and then closes them. The options types keep their names. And the words of each refusal that moved from the compiler to the run of the AppHost (§11.4) |
| The second | The root namespace of the provider packages. It replaces `Assimalign.Cohesion.AppHost`, which decision 24 had proposed for the whole surface | The application builder, the fabric areas and the platform packages declare what an AppHost names in that namespace too, so that a file still has one `using`. "Probably should make this a rule as well": the rule is not written, because no repository file has changed. §12.4 says where it goes |

**What the callback costs, and a correction.** When I answered your message I told you that the callback loses the
compile error for a missing project. That was too small. Compiled, it loses the compiler's check of twenty required
members of seventeen types, of a member written twice and of a write after `Add`. Each of the three is refused when
the AppHost runs, and a build alone finds none of them (§0, point 24). A bare `{` as a statement of a callback is
still a compile error (CS1525, then CS1002), but without the brace rule's sentence.

**What I did not read into the change.** On 2026-11-18 you rejected a callback builder, and that morning the head of
a statement differed from that builder by the verb's name alone. By my reading your change did not bring that
builder back: sections, the predefined workloads and the hatch stood, and inside a callback the members are one flat
list that is assigned. If you meant more than the argument of the verb, the surface did not have it. One point I
kept open without asking: what a type requires as a parameter of the verb, `app.Database.Add("orders-db",
Projects.BookStore_Orders_Database, options => { … })`, which the compiler would check again. I wrote the surface as
you spelled it. That was the state of the morning; the passage below records what the afternoon changed.

**Your three messages of the early afternoon of 2026-11-24, and the two overloads.** At 13:10 UTC you asked what I
thought of the callback, and gave your reason:

> My reasoning was in regards to being able to run logic in the callback, which I foresee as a need eventually

I answered: keep the callback, and take what a type requires out of it, so that the compiler checks it again. At
13:14 UTC you wrote:

> Oh in that case your design is fine then. what if we did something like this:

```text
// Two overloads
app.<Provider>.Add("", new() { /* instantiation overload */ });
app.<Provider>.Add<{Project Typed Parameter}>("", options => { /* callback overload */ });
```

I recommended the pair, with the type argument on both overloads so that a project has one spelling, and listed what
it costs. The first cost was that twelve of the twenty required members are not projects. At 13:19 UTC you wrote:

> Okay I like this design! Let's use it. In regard to item 1 why not create type parameter that can be referenced
> just like the typed parameters for the project references?

| Your sentence | What it decides | What I added to make it whole, **[proposed]** |
| --- | --- | --- |
| "Okay I like this design! Let's use it." | A provider's `Add` has two overloads, an object and a callback, and the project of a program is a type argument. It reverses decision 26, which had made the project a member | That the type argument is on both overloads: I read "this design" as the pair my reply spelled, and your own sketch has no type argument on the object overload. That every verb that declares has both overloads, and not a provider's `Add` alone. That the callback can be left out. An attribute, `[OverloadResolutionPriority(1)]`, on each object overload, without which `new() { … }` is ambiguous between the two (CS0121). That `Projects.X` is a type for a program and stays a value for an AppHost project, so `localStandIn:` keeps its spelling |
| "why not create type parameter that can be referenced just like the typed parameters for the project references?" | Nothing yet: it is a question | My answer, which you have not confirmed. A type argument names a type that exists before the AppHost compiles. A project has one, because the SDK generates a type for each referenced project. An exposure's target is a resource that the same file declares a few lines above, so it is a variable, and a size, a host, a port and a description are values. In the callback overload each is an ordinary argument before the callback, `app.Networking.AddExposure("orders-public", ordersApi, options => { … })`, and the compiler checks an argument as strictly as a type argument |

**What the two overloads cost.** Most of what the callback had taken from the compiler is back: what a type requires
does not compile when it is left out, in either overload. Two checks of 2026-11-23 are in neither overload: a write
after `Add` compiles and is refused when the AppHost runs, and a project type written by hand compiles. The
compiler's message for a missing project is worse as well: it no longer names the project (§0, point 25; §11.4, "Two
overloads"). The six BookStore AppHosts were written in the object overload that afternoon, and since your message
of 16:03 UTC five of them are (below). All six declare what they declared before: each prints the same run, line for
line.

**Your message of 16:03 UTC on 2026-11-24: one zone in the callback overload, and your answers in the open-points
document.** You wrote:

> Ok perfect! How about just update one zone with the callback to demo the two options.

> Also, I've edited the "Application Model v2: open points" with as many of my decisions in each of the tables. If
> it is prefixed with "Decision:" then I've made up my mind. If it's prefixed with "Question:" that means I need
> more context. If it is blank I'm still reviewing. Go ahead and review and solidify my answers by removing those
> "Decision:" prefixes and update the document.

**The zone.** Your sentence names none, and I chose Users: its AppHost has four declarations of four kinds, a
database, a web program, an exposure and a disruption budget, so one file shows the callback overload with a type
argument, with a nested map and with what a declaration requires. It is written in the callback overload in the
example and in the compiled surface, and prints the same run as before. Two things move when a declaration changes
overload. What a type requires stands before the callback as an argument of the verb, so the exposure's target and
the budget's program are no longer members: `app.Networking.AddExposure("users-public", usersApi, options => { …
})`. That spelling is mine and **[proposed]** (the second row of the table of the early afternoon, above). And each
member is an assignment that ends with a semicolon. The file is 37 code lines and 1806 characters against 38 and
1719 in the object overload. The object spelling stays compiled beside it, in `users-object/`, and the measurements
of the six AppHosts still count that one, so that they compare like with like.

**The document.** By "the document" I read the open-points document. I removed the 31 prefixes there, brought its
counts up to date, and answered your two questions in their own lines. Where a prefix came off I capitalised the
first letter of the answer in that document; the table below has your words as you typed them. I also record the 31
here, which you did not ask for in so many words. One rule of reading is mine: an answer such as "agree with your
leaning" decides what that point's line in the open-points document said, and where a row of §15 says more than the
line did, the rest of the row stays **[proposed]**. You typed these answers; none of them is a card, and I asked for
none. This revision builds nothing from them.

| Point | The question, and what its line said | Your words | What they change here |
| --- | --- | --- | --- |
| A4 | How a developer's Database project gets the package that holds IdentityHub's schema. The line: an ordinary package reference at the Cohesion version | "Yes, package reference would be the expected design." | Decided. The question in §15 is answered, and §12.1 no longer guesses |
| A6 | What the five portable types that run no program are: exposure, gateway, egress gateway, egress rule, volume. The line: keep them portable and call them fabric resources, so that "virtual" means only a platform's own object | "What the recommendation stated" | Decided: it answers the follow-up of decision 17. Made the same day, after your word in the thread (below): §7.1, §7.10, `SURFACE.md`, the stubs and the example call the five fabric resources, and a printed run says `fabric` |
| A9 | What `what-if` shows for a change that the deploy will undo, and how defaults behave under the deploy rule. The line: the reset is an ordinary line with no mark, and a default is never written into the stored document, so a new default arrives only with a new API version | "agree with your recommentation" | Those two sentences of decisions 36 and 39 are decided. The rest of both rows stays **[proposed]** |
| A10 | Whether you want to review the names I made up for IdentityHub's database and for the roles. The line: no, leave them to the code review of the implementation | "I'll review it on the pull request once implemented." | The names of decisions 45 and 46 stand as written, **[proposed]**, until that pull request |
| B2 | A failed upgrade is undone by a restore. Upgrades roll forward by default, one minor version at a time. Cost: no in-place downgrade | "agree with assumption" | Default 11, but for the agent protocol's N-1, which the line did not name |
| B4 | The local ResourceManager stores in the embedded SQL engine, and the JSON store is removed | "agree with assumption" | Default 13 |
| B6 | Every area ships a resource type that predefines its workload. Cost: six provider packages that BookStore needs do not exist yet, and the repository has eighteen areas | "Agreed.  Currently we are defining the design so we can begin building out all the missing resources." | Decision 18 |
| B7 | In process, everything runs as one instance, whatever the scale says. Cost: the file does not show it | "Agreed. That is fine and what I would expect" | Decision 20 |
| B10 | One namespace for everything an AppHost writes, which since the morning is your `Assimalign.Cohesion.Fabric.Providers`. Cost: two packages with one type name collide, so type names carry their area | "Agreed. This is a outcome I expected." | Decision 24: the one namespace, and type names that carry their area |
| B12 | The project is a required property, `Project = Projects.X`. The line was written in the morning, before your two overloads, and its cost column told what the callback had taken from the compiler | "Agreed" | Nothing. Your decision of 13:19 UTC made the project a type argument, and it is explicit and about the same point. I did not read "Agreed" on a line written before it as a return to the property (decision 26), and you confirmed that in the thread (below) |
| B13 | A platform's own types are declared through that platform's section, `app.Kubernetes.Add…`, and an AppHost names at least one platform | "Agreed" | Decision 23, for what the line named |
| C1 | Should a type that holds data be locked against deletion by default, and can an AppHost declare a rename? The line: yes to the default lock, and a rename can wait, so that without it a rename of a database is a delete and a create | "Yes. I agree with your leaning." | Decided, and not built: no type sets a default lock yet. On the rename you said more in the thread (below): a database is not renamed in place. Still open, and mine: nothing says who lifts a lock that no declaration wrote |
| C2 | How long is the record of a deploy or of an API change kept? The line: a fixed number of days for each environment, set in the environment's file | "I agree with your lean, but also am curious why this wouldn't be kept indefinitely?" | Decided: a number of days for each environment. Your question is answered below |
| C3 | Should the record of an API change keep the value from before, for an audit? The line: yes, without secrets | "agree with your leaning" | Taken back by you the same day, by my reading of your reply in the thread (below): the record says who changed a resource and when, and not what the value was, as since 2026-11-22 |
| C4 | Can a pipeline fail when a step of a deploy ends held and not applied? The line: yes, as an option of the deploy command | "agree with your leaning" | Decided, and not designed: the option has no name. It is not the gate on overrides that "Tell them nothing" removed, because it looks at a hold and not at a change made through the API |
| C5 | Who may see what the code says for one resource, and reset one changed value from a UI, without deploying the whole application? The line: whoever may change that one resource may read what the code says for it | "agree with your leaning" | Decided. §5.2 has no read of one resource's part of the last deployed document yet |
| C6 | Is a deploy admitted all or nothing, one at a time per application, and never rolled back automatically? The line: yes to all three, as the design is written | "agree with your leaning" | Those three parts of decision 36 are decided |
| D1 | Should a role assignment be able to carry an end time? The line: not in the first version, because it needs a rule for what ends the right | "Not for V1. Add a pin in it as a future state feature." | Decided: none in the first version. The question stays in §15 as the pin |
| D2 | Should an application be able to close, on its own resource, the settings an Operator may change? The line: yes, on the declaration | "agree with your leaning" | Decided, and not designed: the member has no name and the surface does not have it |
| D3 | May the holder of a pause renew it before it expires, and may one holder replace another's pause? The line: yes to both, as the design is written | "agree with your leaning" | The two sentences of §10.5 are decided |
| D4 | Should an Access Administrator be able to grant another application the right to bind to a resource, through the API? The line: no, an Owner or the application's own deployer grants it | "agree with your leaning" | Decided as §10.6 has it |
| D5 | On which resource may a custom role be assigned when it names permissions of two areas? The line: only at the application or above, never on one resource | "agree with your leaning" | Decided. §10.6 does not say so yet |
| D6 | May one apply of the access file both give the role that writes denies and write a deny? The line: no, apply twice, as the example says | "agree with your leaning" | Decided. The example's access file stands |
| D7 | Does a later apply of the access file that leaves an escalated assignment unchanged need the escalate flag again? The line: no, as for a deploy | "agree with your leaning" | Decided. §10.6 states it for a deploy only so far |
| D8 | May an API change add a new setting under a pattern an Operator may change, when the code sets no such key? The line: yes | "agree with your leaning" | Decided |
| D9 | Is a pattern of changeable settings that matches no setting of the declaration an error? The line: a warning when the AppHost runs, not an error | "agree with your leaning" | Decided, and not built: the surface prints no warning yet |
| D10 | Are the escalate flag and the act-as option of `what-if` on the `cohesion` CLI only, or also on a compiled AppHost's own commands? The line: CLI only | "agree with your leaning" | Decided as §11.1 has it |
| F1 | Should a read a program can run without, such as a telemetry address, be exempt from the order? The line: no exemption in the first version | "agree with your leaning" | Decided. The message hub and the configuration store keep waiting for the log space |
| F2 | In which order does a local run deploy an application and its stand-ins? The line: stand-ins first, in the order the AppHost names them | "agree with your leaning" | Decided. §11.3 does not say so yet, and a stand-in's own stand-ins are as open as before |
| F3 | Can a resource wait for another that it reads nothing from? The line: not in the first version | "Yes, we should probably include a `DependsOn(..)` API just to be safe." | Taken back by you the same day (below): no `DependsOn` in the first version, which is what the line said |
| F4 | Is a cycle of references refused at admission, and does a parameter or a secret of the environment delay nothing? The line: yes to both, as the design is written | "agree with your leaning" | Those two parts of decision 47 are decided. What is left of it is the condition and its reasons |

**Your question on the hatch.** In the line of the hatch (one block, `WorkloadHatch`, which cannot change what the
type owns) you typed: "Question: Can you explain two blocks deep?" So that line is not decided. My answer, which is
in the line now: a platform setting on a resource is written inside the hatch's block and, inside that, inside the
platform's block, `WorkloadHatch = new() { Kubernetes = new() { AutoscaleCpuPercent = 70 } }`. One Kubernetes value
on `orders-api` opens two braces below the declaration, where a plain setting such as `Scale` opens none. That depth
is the cost the line named.

**Your question on how long the record is kept.** You agreed to a number of days for each environment and asked why
the record would not be kept indefinitely. Nothing in the design needs an end. The reason for one is that the record
grows with every deploy and every API change. A second reason, old values that some organizations must delete after
a time, fell away with your reply on the value from before (below). I would let the setting also say "keep forever",
and make that the value until someone sets a number. That addition is mine, and you have not confirmed it.

**What is still empty.** Twenty-three lines, which by your message you are still reviewing: ten of the eighteen
design assumptions (the agent in every program, the local stand-in, the hatch's policy, where access is written, the
brace rule, typed outputs, a privileged resource, a vendor's section, one target for each exposure or rule, and the
required stand-in), and all thirteen on IdentityHub's database. They stand as §15 has them. Your answer of the
morning on CPU, memory and node selection still waits for my question back, as the table of that morning says.

**What these answers will change, and when.** As the 31 stood, eight of them changed the compiled surface or a rule
of the ResourceManager. Your message of 16:51 UTC (below) settled three of the eight: the name "fabric resources" is
made (A6), and the `DependsOn` member (F3) and the old values in the record (C3) are taken back. Five are decided
and not built: the default lock on a type that holds data (C1), an application closing its own operable settings
(D2), the warning for a pattern that matches nothing (D9), the days the record is kept (C2) and the deploy option
for a held step (C4). My recommendation is to build them with the first provisioning, which is what your message of
the morning put first. Until then §15 and this passage are where they are written down.

**Your message of 16:51 UTC on 2026-11-24, on five of those answers.** In my reply I had named five places where
your answers ran against the design as it stood. You answered each, in a message and on no card:

| What I had said | Your words | What they decide | What they leave open |
| --- | --- | --- | --- |
| A resource that waits for another it reads nothing from. I said I would leave `DependsOn` out until a real case shows up, because your own rule is that references set the order | "Agreed with your recommendation on `DependsOn`" | No `DependsOn` in the first version. It takes back your answer of the same day in the open-points document | Nothing. If a case shows up, the member is as undesigned as it was |
| The default lock on a type that holds data. I said that with the lock on and the rename postponed, renaming a database is a delete that its own lock refuses | "A rename is a server level functionality, and if you read the database area design. Server level syntax is not part of the design. So this would require a backup, a redeploy of a new instance then a restore" | A database is not renamed in place, and no AppHost declares a rename of one. I read the Database area's design on main again, and it says what you say: a session's statements end at the database, and "there are no server/cluster-level statements and there will not be". So a rename is three steps: a backup, a deploy that declares the database under its new name, and a restore into it | Three things, all mine. The old database still has to be deleted, the default lock refuses that, and nothing says who lifts a lock that no declaration wrote. In the first version none of the three steps goes through the ResourceManager for a declared database: you decided on 2026-11-22 that it ships without a restore there, and what the backup setting does on one is not decided. And I read your sentence as about databases, not about a volume or a log space |
| Your "Agreed" on the line that still called the project a required property. I read it as changing nothing about the type argument | "Ok understood. Yes keep the new typed argument design." | The project stays the verb's type argument (decision 26, reversed by you at 13:19 UTC) | Nothing |
| The value from before in the record of an API change. I said your answer brought back what I had removed after "Tell them nothing" | "I'm actually still fine with telling them nothing in what actually changed. Like I said before the code is the source of truth. If someone deploys and it override a change someone else made via an API then that is expected." | By my reading: the record does not keep the value from before, and your answer to that line in the open-points document is taken back. The record says who changed a resource and when, as since 2026-11-22 | Whether I read you right. The other reading is that you only repeat that nobody is told, and the record still keeps the old value for an audit. I took the first because your sentence speaks of "what actually changed". One word from you turns it |
| The name "fabric resources". I said it was recorded and not made | "Let's go ahead with the rename" | Made the same day, in this document, the stubs, `SURFACE.md` and the example. "Virtual" means a platform's own object and nothing else (§7.10) | "Fabric" also names the three areas under `fabric/`, and the low-level workload is a type of one of them that runs a program. It is physical, and I worded §7.10 so that it is not a fabric resource. A vendor's portable type that runs no program has no example yet |

**Your messages of 18:43 to 19:02 UTC on 2026-11-24: what can wait, platform operations, and the approval.** Four
messages in the thread, on no card:

| Your words | What they decide | What they leave open |
| --- | --- | --- |
| "Can the gap not be addressed later?" | A question, on a rename by backup, redeploy and restore. I answered that those three steps can go through the ResourceManager later, and that one piece has a deadline: who lifts the default lock has to be settled when the lock is built, because until then nobody can delete a locked database | Who lifts a default lock |
| "So in regards to that scenario. I was planning on having a platform specific provider packages. I already knew there were going to be scenarios where a platform couldn't handle every use case for a generic provider. This would be a secondary escape hatch form the platform level where a platform would create and abstraction for exposing platform operations" | A plan in your words: a platform's package may expose that platform's own operations, as a second escape hatch beside the one of §7.3 | Its design. Decision 33 already lets a platform's own type carry actions. An operation of a platform on a resource of a portable type, such as a snapshot of a database's volume, has none |
| "Ok I like your "Here is what I would do" option. With that design could you create a bridge package where the database builds a platform specific backup and restore operation on top of those exposed actions?" | My option, in the words of my reply: "make a platform operation an action in the platform package's catalog, called through the ResourceManager, so that roles, locks and the record apply to it like any other action." That is decided. The bridge package was a question. I answered that the Database area's design makes backup and restore the engine's own operation, the same on every platform, and recommended against a bridge for them | Nothing: your next message dropped the bridge |
| "Ok never mind, scratch the idea. I'm going ahead and approving the V2 design." and "I've answered as many decisions as possible. I want to start building out the new design now." | The bridge package is dropped. That only the bridge is dropped, and that platform operations through the ResourceManager stay, is my reading. v2 is approved, and the build begins | Everything §15 lists as open or **[proposed]**. By my reading it is built as proposed and you review it in the code |

The last message also says how the build runs: "sync up main and use the current local branch", "Cut a branch with
the same name for `cohesion-platforms`", a worker of your choice for the code, "Once the branch is synced start by
removing the old ApplicationModel", and "Utilize podman with the kind". I read "the current local branch" as the
branch checked out in your local clone of cohesion. You asked for "a document I can view that shows the stages and
there statuses": it is the document "Application Model v2: build stages", with twelve stages from the branches to
BookStore end to end. Its fifth, stage 4, is the basic provisioning that your message of the morning put first. The
stages and their order are mine. Nothing is pushed until you say so.

---

## 2. The whole shape

```mermaid
flowchart TB
    subgraph dev["Developer repository"]
        AH["Acme.AppHost (Sdk.Application)<br/>declares the application"]
        ID["Acme.Identity (Sdk.IdentityHub)<br/>Program.cs + UseSqlDatabase"]
        API["Orders.Api (Sdk.Web)<br/>plain Program.cs"]
    end
    AH -->|"emit"| DOC["application.json<br/>typed, apiVersion per type"]
    DOC -->|"PUT, the document wins"| FD
    subgraph rm["ResourceManager resource, one per environment"]
        FD["Embedded Web host<br/>management, agent and /identity routes"]
        IH["IdentityHub, private tier<br/>who: principals and tokens"]
        AZ["Authorization index<br/>what and where: roles and scopes"]
        ST[("Embedded SQL store<br/>resources, operations, events, references")]
        RC["Reconciler<br/>level-triggered, lease per resource"]
        PR["Providers, compiled in<br/>Workloads, Networking, Storage,<br/>and one per area"]
        DR["Platform drivers, compiled in<br/>exactly one platform"]
    end
    FD --> IH
    FD --> AZ
    FD --> ST
    ST -->|"change feed"| RC
    RC --> PR
    PR -->|"fabric children"| RC
    PR --> DR
    DR -->|"apply and observe"| PLAT["Platform<br/>inprocess, docker or kubernetes"]
    PLAT --> W1["identity.web"]
    PLAT --> W2["identity.store"]
    PLAT --> W3["orders-api"]
    W1 -->|"agent"| FD
    W2 -->|"agent"| FD
    W3 -->|"agent"| FD
```

| Layer | Lives in | Holds |
| --- | --- | --- |
| Runtime contract and agent | `libraries/` (Core, the App kernel) | The `COHESION_*` variables, and the platform-neutral agent every program carries (§5.5) |
| Fabric | new `fabric/` root | Envelope, `$ref`, provider and driver contracts, fault contract, application authoring; the Workloads, Networking and Storage areas; the in-process platform |
| ResourceManager | `resources/ResourceManager/` | API, store, reconciler, authorization, system mode; `Sdk.ResourceManager` and `App.ResourceManager` |
| Area providers | `resources/<Area>/…<Area>.ResourceProvider` | One per area (decision 18): the area's resource type, what the type predefines, the section an AppHost writes (`app.Database`, `app.Web`), validators and the pure `Plan`. Carried by the RM and the AppHost, never by the area's own framework |
| Platforms | cohesion-platforms, one package set per platform | `Fabric.<Platform>`: contract, the platform's section and blocks for an AppHost (`app.Kubernetes`, `Kubernetes = new() { ... }`), no client. `Fabric.<Platform>.Drivers`: drivers, fault classifier, system driver |

**What an AppHost author writes (revised 2026-11-18).** One statement per resource, starting at the section that
owns its type: `app.Web.Add<Projects.BookStore_Orders_Api>("orders-api", new() { ... })`. The resource type
predefines the workload, so the author writes the project, as the verb's type argument, the settings, and a size, an
instance count or a disk size where the type's default is wrong (§7.10, §11.4). In the diagram, `Orders.Api` is
declared as a `Cohesion.Web/applications` resource **[proposed]**, and the `orders-api` workload the platform runs
is that resource's private child, which its provider plans.

---

## 3. What v2 removes

You said removing pieces is fine if it makes the design simpler. These go, and nothing replaces them one to one:

| Removed | Why it can go | What covers the need |
| --- | --- | --- |
| The gateway program, `ApplicationGateway.CreateBuilder`, `Sdk.Gateway` | Orchestration moves into a long-running RM with an API | `Sdk.Application` emits a document, and the RM reconciles it |
| `ApplicationModel.Definition`, `ApplicationModel.Gateway`, the gateway store | The document is the contract, and the RM's store is the state | Fabric types and the RM store |
| The per-program opt-in, `builder.Services.AddResource(name, r => r.UseInProcess().UseDocker()…)` | A program should not know where it runs | The App kernel's agent turns on when `COHESION_CONTROL_PLANE_ENDPOINT` is set. When it is unset, the program is a plain program |
| The 18 `<Area>.Hosting.ApplicationModel` packages | Their job (turn settings into actions, publish a manifest) is gone | Each area ships a resource provider instead (decision 18). Its resource type declares its actions and predefines its workload; settings are spec |
| The platform instance halves (`Hosting.Docker`, `Hosting.Kubernetes`) and `platforms/Shared/InstanceControlPlaneListener.cs` | A platform package cannot ride inside a generated AOT tier program (§8.9). A Lease-based channel also trusts what the instance says about itself | One platform-neutral HTTPS agent, whose identity the platform's own token proves (§5.5) |
| Instance-published action manifests and stateful action snapshots (G38) | They are a second desired-state channel (§6.1) | Actions come from the provider's closed catalog; a change made through the API is a spec PATCH that holds until the next deploy (§6.1). What is made through the API and is not spec, a deploy leaves alone: a hold, an authorization entry made through the API, an approval (decision 35) |
| Inbound control-plane listeners in instances | The RM dialling an endpoint the instance announced is exactly the attack in §5.5 | The agent pulls action invocations over its own outbound connection |
| Parent/child gateways (G26) | One RM per environment | Later, if ever: a management RM that installs other RMs (§9.7) |
| The v5 `ResourceId` derived from the path | A move would change the identity, which is Azure's mistake | A server-assigned UUIDv7 `uid`; the path is only an address (§4.1) |
| COHRES003 | Its subject, the Gateway assemblies, is gone | COHRES005 and COHRES006 guard `fabric/` instead (§12) |
| The JSON file store for local runs | A second store implementation hides production bugs | The local RM uses the same embedded SQL store as production |

Kept, because they were the hard-won parts:
- the GK5/GD5 rule that separates the revision from the workload hash (now inside each driver);
- the program is never PID 1;
- workloads outlive their control plane;
- the in-process program bridge (renamed `ProgramBridgeGenerator`);
- epoch fencing, now per resource.

One more thing went on 2026-11-18, from the AppHost and not from the repository: **the workload an author wrote by
hand.** An AppHost no longer declares ports, mounts, node pools or requests for an area's program. The area's
resource type predefines them, the environment places and sizes them, and one hatch covers the exceptions (§7.10).
The low-level `app.Workloads` section stays for a program that is not a Cohesion area.

---

## 4. The resource model

### 4.1 Address and identity

```
/environments/{env}                                                          environment: binds the platform
/environments/{env}/groups/{group}                                           optional, flat id (§10)
/environments/{env}/applications/{app}                                       application: scope and lifecycle owner
/environments/{env}/applications/{app}/providers/{Namespace}/{type}/{name}   resource
```

- **`id` is the address.** It can change when a resource moves between applications.
- **`uid` is the identity.** A UUIDv7 the RM assigns at create; it never changes and is never reused. Owner
  references, `$ref` edges, role assignments, operations and platform labels all use the `uid`. **[Likely]** This is
  the one decision that is cheap now and very costly to retrofit.
- **A composite's private child** gets a dotted name, such as `…/Cohesion.Workloads/workloads/identity.store`.
  User names cannot contain a dot, so the two never collide. Since 2026-11-18 every physical resource of an area's
  type has at least one private child, the workload its provider plans (§7.10). A low-level workload has none.

### 4.2 The envelope

The envelope is v1's, with four changes, marked in the comments. The example is a workload that an AppHost declared
directly, which is now the low-level case (`app.Workloads`). On the sections surface a web program such as
`orders-api` is declared as a physical `Cohesion.Web/applications` resource **[proposed]**, and its
`Cohesion.Workloads/workloads` resource is that resource's private child. The envelope, the four changes and the
examples in §5 and §6 that use this workload work the same way for both. **[proposed]** Only a resource that a
document declares has an override: where `orders-api` is a `Cohesion.Web/applications` resource, the override of this
example is on that resource and never on its private workload (§7.1). Nothing in the envelope marks an override. In
the example `alice` set `Cors:Origins`, which the last deployed document leaves out, and the envelope shows the value
in `spec` and no more (§6.1). One field is not in the example. Since 2026-11-21 an area's resource also carries
`spec.operableSettings`, the list from its declaration of the settings that on-call may change, and its type marks
that field as not patchable (§10.6, decision 41; the field's name is mine and **[proposed]**). A low-level workload,
which the example is, has no operable settings in the first version.

```jsonc
{
  "id":  "/environments/prod/applications/orders/providers/Cohesion.Workloads/workloads/orders-api",
  "uid": "0193a4f2-7c1e-7d40-9b1a-5e2f0c8d1a77",
  "type": "Cohesion.Workloads/workloads", "apiVersion": "2026-12-01",
  "metadata": {
    "generation": 9, "etag": "\"0x8DD2F\"",
    "owner": "0193a4e0-…",                          // uid of the application, or of a composite
    "visibility": "public",                         // "private" for a composite's child
    // CHANGE 1: the last deploy (§6.1). No "hold": this resource is not held
    "lastDeploy": { "operation": "/environments/prod/operations/op-38", "by": "ci:orders-pipeline",
                    "at": "2026-12-01T14:02:11Z" },
    "finalizers": ["Cohesion.Workloads"],
    "labels": { "cost-center": "retail" }           // views only: never grants, never inherits
  },
  "spec": {
    "source": { "image": "registry.acme.example/orders-api@sha256:9b1e…" },
    "replicas": 3,
    "settings": {
      "Orders:Database": { "$ref": "Cohesion.Database/databases/orders-db", "path": "outputs.connectionSecret" },  // CHANGE 2: structural refs
      "Cors:Origins": "https://shop.acme.example"   // the override: the last deployed document leaves this key out, and nothing here marks it
    },
    "ports": [{ "name": "http", "port": 8080 }],
    "platforms": { "kubernetes": { "apiVersion": "2026-12-01", "nodeSelector": { "pool": "general" } } }      // CHANGE 3: typed escape hatch (§7)
  },
  "status": {
    "observedGeneration": 9, "provisioningState": "Succeeded",
    "conditions": [{ "type": "Ready", "status": "True" }],
    "outputs": {
      "url": "http://orders-api.acme-orders.svc:8080",
      "platform": { "kubernetes": { "deployment": "orders-api", "namespace": "acme-orders",           // CHANGE 4: the platform read side
                                    "selector": { "cohesion.assimalign.com/uid": "0193a4f2-…" } } } },
    "lastOperation": "/environments/prod/operations/op-61"
  }
}
```

**CHANGE 1 was revised on 2026-11-19, and again on 2026-11-22.** It was a list of owners per spec field, and that list
is gone with the rule that needed it (§6.1). Until 2026-11-22 I proposed three members of `metadata` in its place. The
one in the middle listed the resource's differences from the last deployed document, with who made each, and it is
gone: you decided that day that nothing lists such a change (§1). Two members remain. The first rests on decision 36
and is **[proposed]**. The second is the hold of decision 35, which you accepted on 2026-11-21:

- **`lastDeploy`** is the operation, the principal and the time of the last admitted deploy of the application this
  resource belongs to.
- **`hold`** is the break-glass pause: who, why and until when. The action `pause` sets it, and the action `resume` or
  its expiry lifts it (§6.1, §10.5). It is absent when the resource is not held, as in the example. A held resource
  carries:

  ```jsonc
  "hold": { "by": "alice", "reason": "incident 4411", "until": "2026-12-03T06:00:00Z",
            "operation": "/environments/prod/operations/op-62" }
  ```

A deploy writes `spec`. It never writes `metadata.hold`, `metadata.labels` or `status` (decision 35, decided by you
on 2026-11-21).

`observedGeneration < generation` still means "the reconciler has not caught up". It is the single most useful
debugging signal in the design. **[Certain]** A held resource is one case where it stays behind on purpose, and
`metadata.hold` says why. A schema change that waits for approval is another, and it is not a hold (§8.11, §10.5).

### 4.3 The environment

An environment is a resource that the system layer creates (§9). It binds one platform and carries the policy
for escape hatches, and since 2026-11-18 it also says where each class of resource runs and what each size means:

```jsonc
{ "id": "/environments/prod", "type": "Cohesion.Environments/environments", "apiVersion": "2026-12-01",
  "spec": {
    "platform":  { "name": "kubernetes", "apiVersion": "2026-12-01" },     // exactly one platform: no mixing
    "policy":    { "emulation": "deny", "patches": "allow", "rawManifests": "allow",
                   "rawKinds": { "allow": ["cert-manager.io/*", "autoscaling/v2/*", "policy/v1/PodDisruptionBudget"] },
                   "privileged": { "allow": ["networking"] } },            // [proposed] who may run a privileged type
    "placement": {
      "statefulTiers": { "allowed": ["dedicated"], "default": "dedicated" },
      "classes": {                                                         // [proposed] where each class runs
        "stateless": { "kubernetes": { "nodeSelector": { "pool": "general" } } },
        "stateful":  { "kubernetes": { "nodeSelector": { "pool": "stateful" }, "storageClass": "fast-ssd",
                         "tolerations": [ { "key": "dedicated", "value": "stateful", "effect": "NoSchedule" } ] } },
        "edge":      { "kubernetes": { "nodeSelector": { "pool": "edge" }, "gatewayClass": "public",
                         "tolerations": [ { "key": "edge", "value": "true", "effect": "NoSchedule" } ] } } },
      "sizes": {                                                           // [proposed] what each size means here
        "small":  { "cpu": "250m", "memory": "256Mi", "memoryLimit": "512Mi" },
        "medium": { "cpu": "500m", "memory": "1Gi",   "memoryLimit": "2Gi" },
        "large":  { "cpu": "1",    "memory": "2Gi",   "memoryLimit": "4Gi" } } },
    "groups":    { "orders": "orders-team", "identity": "platform" },      // application → group (§10), declared, not a deploy flag
    "parameters": { "publicHost": "shop.acme.example",                     // values the environment supplies (§7.4)
                    "paymentsHost": "pay.acme.example" } } }
```

No resource crosses environments; moving between them is always a redeploy. **[Certain]**

Three keys are new with predefined workloads (§7.10). All three are **[proposed]**: the stubs carry sizes and classes
as labels and resolve nothing.

- **`placement.classes`.** Every physical type has a class: `stateless`, `stateful` or `edge`. The environment maps a
  class to placement: node pool, tolerations, the storage class and, for `edge`, the gateway class. A class also
  places things that are not workloads, such as a gateway, which is why the map is under `placement` and not under a
  workloads key.
- **`placement.sizes`.** A size is a name. The environment maps it to a CPU request, a memory request and a memory
  limit.
- **`policy.privileged.allow`.** It lists the applications that may run a physical resource whose type needs
  privilege from the platform. BookStore has one, `site-vpn`: a `VpnGateway` needs the host's network and
  `NET_ADMIN`. The same list gates a hatch that writes `HostNetwork` or `Capabilities`. Admission refuses every
  other application.

An AppHost never names a class for a resource of an area's type, and it names a size only where the type's default
is wrong (`Size = Size.Large` on `orders-db`). The one exception is the low-level workload, which predefines nothing
and may write its class. Admission refuses a document that uses a size or a class the environment does not define.

What this replaces: five environment parameters that the builder AppHosts read by hand (`generalPool`,
`statefulPool`, `edgePool`, `statefulStorageClass`, `gatewayClass`). What it costs: three sizes are coarser than a
number, so two BookStore resources now request more than they did (§7.10). Where size and placement come from is
decision 19, which is open. Its card was withdrawn on 2026-11-24 (§1).

---

## 5. The ResourceManager resource

### 5.1 What is inside it, and the tiers you designed

```
resources/ResourceManager/
├── Assimalign.Cohesion.ResourceManager/           area root, DI-free: route and error contracts, IAccessEvaluator
├── Assimalign.Cohesion.ResourceManager.Hosting/   runtime: Web host and routes, store, reconciler, authorization index, system mode
├── Assimalign.Cohesion.ResourceManager.Refs/      App.ResourceManager producers
└── Assimalign.Cohesion.ResourceManager.Runtime/
sdks/Assimalign.Cohesion.Sdk.ResourceManager/
```

The RM's private tiers are the ones you described in note 4. They are composed at compile time, ship as one
version, and are never rows in the RM's own store:

| Tier | What it does | How it is composed | Placement |
| --- | --- | --- | --- |
| Web | The HTTP host for every route in §5.2 | A component, in process | Never placed: Web is a component, not a tier |
| IdentityHub | Tokens, JWKS, principals, directory | `IdentityHubComposition`, which reads no `COHESION_*` variable. Its routes are mounted under `/identity` on the RM's one listener | In process |
| Database | Two engine roots on one volume: `rm` and `identity` | The same store service that a customer hub's private database uses (§8.4), on an InMemory transport. Since the second revision of 2026-11-22 the `identity` root gets its schema from the hub's database package, as every hub's database does (§8.12, **[proposed]**) | Embedded, fixed in v1. Never a database that an AppHost declares: an AppHost deploys through the RM (§8.12) |

- **The RM never reconciles itself.** Kubernetes learned this with static pods and self-hosted control planes.
  The system layer deploys the RM (§9). **[Likely]**
- **Private framework pairs.** `ResourceManager.Hosting` takes `CohesionPrivateProjectReference` to
  `IdentityHub.Hosting`, `Database.Sql` and the rest, and `App.ResourceManager` lists them as
  `CohesionFrameworkPrivateAssembly`. The RM builder exposes its own proxy option types, such as
  `ResourceManagerClientOptions`. Exposing `IdentityHubClientOptions` instead would fail the RM program with CS0012
  against the reference pack. **[Certain mechanism]** **[proposed]** Since the second revision of 2026-11-22 "the
  rest" includes the hub's database package, `Assimalign.Cohesion.IdentityHub.Sql.Schema`, which
  `IdentityHub.Hosting` takes as a private pair for the private database (§12.1).
- **Two relationships, kept apart.** The RM *embeds* `IdentityHub.Hosting` for its own authentication. It
  *carries* `IdentityHub.ResourceProvider` to manage customers' IdentityHubs.

```csharp
// The RM program. The stock image per platform is exactly this program (decision 6).
var builder = ResourceManagerApplication.CreateBuilder(args);  // args[0] == "system": a system runner; Build() never runs (§9.3)
builder.Services.AddKubernetesPlatform(k => k.InCluster());    // one platform, a compile-time reference (component integration)
builder.Providers.AddIdentityHub().AddDatabase();              // one per area the environment uses (decision 18);
                                                               // Workloads, Networking and Storage are always on
builder.System(system => system
    .Endpoint(new Uri("https://rm.acme.internal"), tls => tls.FromSecret("acme-rm-tls"))
    .Store(store => store.Size("20Gi"))
    .Backups(backups => backups.Online(every: TimeSpan.FromHours(6), keep: 28)));
await builder.Build().RunAsync();
```

### 5.2 The management routes (your risk 1)

**Decided by you, 2026-11-19 (decision 33).** The RM serves every resource's API on its one listener. A provider ships
types and actions and never a web service of its own. That holds for a Cohesion type and for a platform's own object
alike: a Kubernetes NetworkPolicy is read, patched and operated through the routes below, exactly as `orders-db` is.
The UI you will eventually build is one more client of this table, beside the CLI and a pipeline.

Every route is served on the RM's single HTTPS listener, versioned per type with `?api-version=`. The table is the
whole management API. The rows marked **[proposed]** are what a UI and the deploy rule need and the earlier draft
lacked. On 2026-11-21 you accepted decisions 35 and 38 as their rows in §15 are written, and decided the roles
(decisions 40 to 44, §10.6). What those decisions state in a row below is decided: what a PATCH is and who may send
one, that nothing is created through the API inside an application, the origin of an authorization entry, and the two
read routes for role definitions. With decision 38 the list routes are decided too. A mark that stays is on what rests
on decision 36 or 39, or on a detail that no row of §15 states, and it waits for your word. The GET of the last
deployed document was one such until the evening of 2026-11-21: row 38 names the route, and you decided that evening
that the RM keeps the document (the first sentence of decision 36, §1). That `migrate` converts the document, and what
the answer carries then, stays **[proposed]**. The names of the roles design are mine and **[proposed]**. What they do
is decided.

| Route | Verb | What it does | Permission (§10) |
| --- | --- | --- | --- |
| `/environments/{env}/applications` | GET | Lists the applications (decision 38) | `applications/read` **[proposed]**; the list is filtered by it |
| `/environments/{env}/applications/{app}` | PUT | Deploys the application document: every resource it declares becomes exactly what the document says (§6.1). Since 2026-11-21 the document may also declare roles (§10.6) | `applications/write`, plus a check per resource. For a role the document declares or changes: `roleDefinitions/write` in the application and the two subset rules, checked only on what the document adds or changes against the last deployed document. `?escalate=true` lifts both subset rules for an Owner of the environment (§10.6) |
| `/environments/{env}/applications/{app}` | GET | **[proposed]** The application and its resources. It counts no overridden resources and lists no resource that someone deleted through the API, which you decided on 2026-11-22 (§6.1) | `applications/read` **[proposed]**; its resources are filtered by `{type}/read` |
| `/environments/{env}/applications/{app}` | DELETE | Runs as a deploy of an empty document, then deletes the application. **[proposed]** API-made authorization entries at its scopes go with it, by containment | Per resource: `delete`, locks, in-use |
| `/environments/{env}/applications/{app}/document` | GET | The last deployed document, as emitted (decision 38 names the route, and you decided on 2026-11-21 that the RM keeps the document, which is the first sentence of decision 36). **[proposed]** `migrate` converts it, and it then carries `convertedFrom` and `convertedAt` (§9.6) | `applications/read` **[proposed]**, and `{type}/read` on every resource the document declares |
| `/environments/{env}/applications/{app}/resources` | GET | Lists the application's resources (decision 38) | `applications/read` **[proposed]**; the list is filtered by `{type}/read`, and private children are skipped (§10.5) |
| `{resourceId}` | GET | Read. The answer lists no override of the resource, which you decided on 2026-11-22 (§6.1) | `{type}/read` |
| `{resourceId}` | PATCH | A change of one resource's spec, which holds until the next deploy of the application (§6.1). It is a JSON merge patch (decision 38). What it changes is an override, and nothing lists it (decided by you, 2026-11-22). **[proposed]** The same request may also set `metadata.labels`, and a label is never an override | `{type}/write`, or for every changed path the part that covers it, or `{type}/settings/write` at an operable key of `spec.settings`. One uncovered path refuses the whole PATCH with 403 `PathNotPermitted` (§6.1, §10.6) |
| `{resourceId}` | DELETE | Delete one resource. If the last deployed document declares it, the next deploy creates it again (decision 35) | `{type}/delete`, locks, in-use |
| `{resourceId}/actions/{action}` | POST | A provider action from the closed catalog. Returns an operation | `{type}/actions/{action}` |
| `{resourceId}/events` | GET | Append-only events, newest first | `{type}/read` |
| `{resourceId}?$expand=children` | GET | A composite together with its private children | `Cohesion.Resources/private/read` |
| `/environments/{env}/operations/{id}` | GET | One operation: steps, error and faults. **[proposed]** A deploy's steps name each resource it changed (decision 36). No operation says what a PATCH changed, beyond the notice for a one-way field, or which change of a deploy undid one (§6.1) | `read` on the operation's target |
| `/environments/{env}/whatIf` | POST | Admission, plan and driver preflight, with no writes. **[proposed]** It compares the document with what is stored now, so a change made through the API that the deploy would reset is one more line under `Changes from code`, with no mark (§6.1). It takes the environment's document or a PATCH of one resource as well as an application document, so that a UI can show what a change costs before it saves. Since 2026-11-21 the answer also lists the roles, the declared assignments and the operable keys that the document changes (§7.5) | As for the write it simulates (**[Likely]**: nothing decided since withdraws it), or `environments/whatIf`, the one permission of What-If Reader (§10.6) |
| `/environments/{env}`, `…/platform`, `…/providers` | GET | The environment; the platform's contract versions and capabilities; the type and action catalog. **[proposed]** Since 2026-11-21 the catalog also carries, for each type, its parts with their paths, the operable keys its provider lists and the sections it reserves, and for each action whether it is marked `Operate`, whether it is Sensitive and its `PatchesSpec` paths (§7.1) | Reader |
| `/environments/{env}` | PUT · PATCH | **[proposed]** The environment's own document, under the same rule (§6.1). `environment apply` is the PUT | `environments/write` **[proposed]** |
| `/environments/{env}/access` | PUT | **[proposed]** The access file (§10.6). `access apply` is this PUT. It creates, changes and removes the entries whose origin is `accessFile`, and no others. Since 2026-11-21 the file may define roles too: their origin is `accessFile` and their home scope is the environment (§10.6) | `Cohesion.Authorization/*` writes at the environment, with the subset rule at assignment; a deny in the file takes `denyAssignments/write`, the Deny Administrator's right. A role the file defines takes `roleDefinitions/write` at the environment and the subset rule at definition. `?escalate=true` lifts both subset rules for an Owner of the environment (§10.6) |
| `{scope}/providers/Cohesion.Authorization/{type}/{name}` | PUT · DELETE | **[proposed]** An API-made authorization entry at a scope. `{type}` is `locks`, `roleAssignments` or, for a deny, `denyAssignments`; a bind grant is a role assignment (§10.6). The route gives the entry the origin `api`, and no deploy touches it (§6.1). An assignment made here names a predefined role (decision 43). **[proposed]** One that names a custom role is refused with `RoleNotAssignableHere` | `locks/write` or `roleAssignments/write` at the scope, with the subset rule at assignment on the role's resolved rights; `delegate` lifts it for four kinds of role, and `?escalate=true` for an Owner of the environment. Deleting a lock takes `locks/delete`, which only Owner holds; a deny takes `denyAssignments/write`, the Deny Administrator's right (§10.6) |
| `{scope}/providers/Cohesion.Authorization/{type}` | GET | Lists the entries at a scope, each with its origin (§10.6, decisions 35 and 38) | `locks/read`, `roleAssignments/read` or `denyAssignments/read` at the scope; the list is filtered by it |
| `{scope}/providers/Cohesion.Authorization/roleDefinitions` | GET | Lists the role definitions at a scope (§10.6, decision 43) | `roleDefinitions/read` at the scope |
| `{scope}/providers/Cohesion.Authorization/roleDefinitions/{name}` | GET | One role: its origin, its home scope, its base and the permissions it adds, with any name that is suspended or no longer resolves. The API defines no role in the first version. **[proposed]** A PUT or DELETE answers 405 | `roleDefinitions/read` at the scope |
| `/environments/{env}/providers/Cohesion.Authorization/checkAccess` | POST | Explains an access decision | Its own action |
| `/system`, `/system/health`, `/system/maintenance` | GET · GET · POST | Read-only installation record, health, maintenance mode | `system:admin` only |
| `/identity/…` | various | IdentityHub's token, JWKS and discovery routes. Issuer: `https://rm.acme.internal/identity` | Public, or client authentication |
| `/agent/v1/report`, `/agent/v1/actions` | POST · GET | Workload agents report conditions and long-poll for action invocations | The workload's own platform identity (§5.5) |

Every error uses one envelope:

```jsonc
{ "error": { "code": "ValidationFailed", "target": "/environments/prod/applications/orders",
             "message": "1 resource failed validation.",
             "details": [ { "code": "ExtensionFieldUnknown", "target": ".../workloads/orders-api",
                            "path": "spec.platforms.kubernetes.nodeSelecter",
                            "message": "The kubernetes extension 2026-12-01 for Cohesion.Workloads/workloads has no field 'nodeSelecter'." } ] } }
```

- **Every write returns an operation.** `202 Accepted` with `Operation-Location`. One operation resource, not
  ARM's split two-header protocol.
- **No access trace in error bodies.** 403 and 404 bodies never say which assignment decided, because that would
  reveal that a private resource exists. Traces come only from `checkAccess`. **[Likely]** The 403 `PathNotPermitted`
  of a PATCH (§10.6) keeps to that: it names each refused path and the permission that path needs, never an
  assignment. It comes only after the read check, so a caller who may not read the resource gets the 404 or 403 it
  got before, and learns nothing about paths.
- **A deploy is the application PUT (decided by you, 2026-11-19; decision 34).** It makes each resource the document
  declares exactly what the document says. A field the document leaves out goes back to its default, even if a PATCH
  had set it. It never answers 409 because of an earlier PATCH of a resource it declares (§6.1). My consequence, and
  not in your words (§1): no field has an owner, so the conflict error of the earlier draft is gone and there is
  nothing to force. It creates what the document adds, and it deletes a resource only when the last deployed document
  declared it and the new document does not (decision 35, decided by you on 2026-11-21). It replaces the stored last
  deployed document (the first sentence of decision 36, decided by you on 2026-11-21). **[proposed]** for what follows
  (decision 36): it does so in the same transaction (§5.3), and its operation names in its steps each resource it
  changed. That operation has no separate list of what the deploy undid, which you decided on 2026-11-22 (§6.1).
- **A PATCH changes one resource's spec.** Between deploys it holds: that is part of your rule. What a PATCH is and
  who may send one you decided on 2026-11-21 (decisions 38 and 41). It is a JSON merge patch, and it honours
  `If-Match`. It is admitted as a PUT of the resource it would produce: stages 2 and 3 of §7.5 run on the merged spec,
  a PATCH that admission refuses stores nothing, and its errors are the deploy's. Every spec field may be patched
  unless its type marks it as not patchable, and a PATCH of such a field is refused with `FieldNotPatchable` (§6.1).
  It needs `{type}/write`, or a narrower right that covers every path it changes: a part, or `{type}/settings/write`
  at an operable key. One uncovered path refuses the whole PATCH (decision 41, §10.6). The answer to a PATCH says
  nothing about a later deploy undoing it (decided by you, 2026-11-22; §1). **[proposed]** for the rest. A UI always
  sends the `etag` it read. The answer says what applying the change costs and, for a field its type marks one-way,
  that the next deploy cannot undo it (§6.1). The same request may set `metadata.labels`. A label is not an override
  and reconciles nothing, because labels are for views only (§4.2).
- **Nothing is created through the API inside an application in the first version** (decision 38, decided by you on
  2026-11-21). No route creates a resource there: resources come from documents, and a UI changes and operates what
  exists. Authorization entries are the one exception. A role definition is not one: it comes from a document or from
  the access file, and the API only reads it (decision 43, §10.6). This differs from Azure's incremental mode, which
  leaves alone a resource that exists and that the template does not declare. Here such a resource cannot come to
  exist, and a deploy deletes only what the last deployed document declared. That is closer to a deployment stack,
  which deletes or detaches only the resources it manages. **[Certain]** for both Azure behaviours; §6.1 has
  Microsoft's words.
- **The environment and authorization entries are written through this table too** **[proposed]**. The earlier draft
  had only a GET for the environment and no route for a lock, a role assignment or a deny that a person makes. The
  environment's document follows the deploy rule like an application's. An entry made through the authorization route
  is an API-made entry, which no deploy touches, and the list route shows every entry at a scope with its origin
  (§10.6). The type names in that route are `locks`, `roleAssignments` and, for a deny, `denyAssignments`. The access
  file has a PUT of its own, so that the origin of its entries is `accessFile`. The origin of an entry is set by the
  route it came through, never by the caller.
- **`applications/read` and `applications/write` are the application's own actions** **[proposed]**. They are actions
  on the application, which is a scope. They are not the `read` and `write` of the type `Cohesion.Web/applications`,
  which this document always writes as `{type}/read` and `{type}/write`.

### 5.3 The store

The store keeps v1's tables, plus identity, the last deployed document, references and authorization. Since
2026-11-21 authorization has a second table, `ROLE_DEFINITION`, for the custom roles of §10.6 (decision 43):

```mermaid
erDiagram
    RESOURCE ||--o{ RESOURCE : "contains and owns"
    RESOURCE ||--o{ REFERENCE : "from"
    RESOURCE ||--o{ OPERATION : "targeted by"
    RESOURCE ||--o{ EVENT : "emits"
    RESOURCE ||--o{ AUTHZ_ENTRY : "is scope of"
    RESOURCE ||--o{ ROLE_DEFINITION : "is home scope of"
    RESOURCE ||--o{ PATH_ALIAS : "was addressed as"
    RESOURCE ||--o| DEPLOYED_DOCUMENT : "last deployed document of"
    RESOURCE {
        uuid uid PK "UUIDv7, immutable"
        string id UK "current address"
        string type
        string apiVersion
        uuid parentUid "containment"
        uuid ownerUid "lifecycle"
        string visibility "public or private"
        long generation
        long observedGeneration
        string etag
        json spec
        json hold
        json labels
        json status
        string outputsHash
        long leaseEpoch
    }
    REFERENCE {
        uuid fromUid PK
        uuid toUid PK
        string path PK
        uuid bindHolder "consuming application identity"
        string state "Bound or BindRevoked"
    }
    DEPLOYED_DOCUMENT {
        uuid scopeUid PK "an application, or the environment"
        json document "as emitted: references unresolved, no defaults filled in"
        string hash "of the document as emitted"
        string principal
        datetime at
        string operationId
        json convertedFrom "the apiVersions it was emitted at, after a conversion"
        datetime convertedAt
    }
    OPERATION {
        string id PK
        uuid targetUid
        long generation
        string kind
        string state
        json steps
        json faults
        string principal
        datetime at
    }
    EVENT {
        long seq PK
        uuid resourceUid
        string reason
        string message
        datetime at
    }
    AUTHZ_ENTRY {
        uuid assignmentUid PK
        uuid scopeUid
        uuid principalId
        string kind "allow, deny or lock"
        uuid roleUid
        string origin "document, accessFile, api or system"
        uuid originUid "the application, the environment, the principal, or the composite"
    }
    ROLE_DEFINITION {
        uuid roleUid PK
        string name
        uuid homeScopeUid "an application, or the environment"
        string basedOn "a predefined role, or none"
        string description
        json permissions "names, never bits"
        string origin "the route that wrote it"
        uuid originUid "the application, or the environment"
    }
    PATH_ALIAS {
        string oldId PK
        uuid uid
    }
```

- **One change feed, three consumers:** the reconcile queue, the authorization index (with its own cursor, so a
  reconcile backlog never delays a revocation), and the reference index.
- **The lease epoch per resource** replaces the gateway-wide epoch (G35). Reconcile workers can scale out with the
  same fencing guarantee. **[Likely]**
- **The last deployed document** (the first sentence of decision 36, decided by you on 2026-11-21). One row per
  application: the last deployed document, as emitted. **[proposed]** for the rest of this bullet. "As emitted" means
  the last admitted document with references unresolved, no defaults filled in and its own apiVersions, which for
  defaults and references is the rule of decision 39. The conversion by `migrate` is a proposed exception to it. There
  is one more row for the environment's own document (decision 39), and each row has its hash, the principal, the time
  and the operation. The deploy's transaction replaces it, and the migrate task of §9.6 converts it together with the
  stored specs. It is the last document the RM admitted, whether or not its rollout finished: it says what was asked
  for, and `observedGeneration` says what runs. `hash` stays the hash of the document as it was emitted, and a
  converted row says so in `convertedFrom` and `convertedAt` (§9.6). It never holds a secret value: a document carries
  a secret as a reference, as spec does (§6.2).
- **No table stores an override, and the RM computes none** (§6.1). You decided on 2026-11-22 that nothing lists a
  change made through the API. The rest of this bullet is my consequence of that (§1). An override is a difference
  between a resource's `spec` and the last deployed document, and the RM does not compute, store, count, list or
  report one. The operation of a PATCH, and of an action marked as patching spec, is an operation like every other. It
  no longer stores the paths it changed or their previous values, and no operation is kept until a resource's next
  deploy for the sake of a list. So the operation log says who changed a resource and when, for as long as that
  operation is kept, and not what the value was before. A deploy's operation keeps no separate list of what the
  deploy undid. **[proposed]** It names in its steps each resource the deploy changed (decision 36).
- **What a deploy never writes has its own columns** (decision 35, decided by you on 2026-11-21). `hold` on a
  resource is the break-glass pause (§10.5). `labels` are for views only, and **[proposed]** a PATCH sets them
  (§5.2). `origin` and `originUid` on an authorization entry say where it came from: an application's document; the
  access file, which is the environment's access document, kept in source (§10.6); a principal through the API; or
  the RM itself, for a composite's own deny (`system`). The origin `system` takes the place of the earlier `system`
  column. A deploy changes only the entries whose origin is its own document (§6.1, §10.6).
- **A custom role is a row of `ROLE_DEFINITION`** (decision 43; the table's and the columns' names are mine and
  **[proposed]**, and what they hold is decided). The row stores permission names, never bits: each RM build
  resolves the names into its own index. A name in a namespace this RM does not serve is left out with the notice
  `Inapplicable`, as an action in a platform namespace already was, so one access file still fits every RM. A name
  the RM should know and does not is refused with `RolePermissionUnknown`. `origin` and `originUid` say which
  document wrote the row, as they do on an authorization entry: a deploy writes the roles its own document declares,
  and `access apply` those of the access file. The rest is fine print and **[proposed]** (§10.6, decision 45): a
  predefined role has the origin `catalog` and no row, and its `roleUid` is fixed in the catalog; the key is home
  scope and name; the row also holds the principal, the time and the operation; and a write of a definition is an
  authorization write, which goes through the change feed and returns an epoch.

### 5.4 Platform errors bubble up as data

Today the Kubernetes watch collects failing reasons in a `HashSet` and throws an `InvalidOperationException` with a
formatted string (`ErrorMessages.WorkloadFailed`). The reason survives only as text. **[Certain]** Your answer 1
needs it as data.

```csharp
namespace Assimalign.Cohesion.Fabric;

public sealed record FabricFault(
    FaultCode Code,                 // Cohesion's closed, platform-neutral catalog (table below)
    FaultDisposition Disposition,   // Transient: requeue with backoff. NeedsChange: fail the operation at once (rule 7)
    string Message,                 // a Cohesion sentence that names the resource
    PlatformDetail Platform);       // verbatim: never dropped, never rewritten

public sealed record PlatformDetail(
    PlatformName Platform, string Reason, string? Object, string? Message,
    IReadOnlyList<PlatformEvent> Events,
    string? Output);                // bounded tail of the program's own output, after a redaction hook

public interface IFabricFaultClassifier   // implemented by each platform package
{
    FabricFault Classify(PlatformDetail detail, ResourceUid resource);   // an unknown reason becomes PlatformError, detail intact
}
```

| Platform reason | `FaultCode` | Disposition |
| --- | --- | --- |
| Kubernetes `ImagePullBackOff` or `ErrImagePull` whose event says 401, 403 or "manifest unknown"; Docker "pull access denied" | `ImageUnavailable` | NeedsChange |
| The same reasons with 429, a registry 5xx, or a timeout | `ImageUnavailable` | Transient, with a cap |
| `CrashLoopBackOff`; an in-process entry point that threw | `WorkloadCrashing` | NeedsChange |
| `CreateContainerConfigError` (a missing ConfigMap or Secret key) | `ConfigInvalid` | NeedsChange |
| ReplicaSet `FailedCreate`: PodSecurity, quota or webhook denial (no pod ever exists) | `PlatformForbidden`, `QuotaExceeded` | NeedsChange |
| `FailedScheduling: Insufficient cpu` | `Unschedulable` | Transient until the startup window ends, then NeedsChange |
| Server-side apply conflict with another field manager | `OwnershipConflict` | NeedsChange |
| Platform API 5xx or timeout | `PlatformUnavailable` | Transient |

- **Platforms add reasons, never codes.** The CLI, a future portal and parent providers stay platform-blind.
  **[Likely]**
- **The driver reads more than pods.** It reads the Deployment's `ReplicaFailure` and `ProgressDeadlineExceeded`
  conditions and the current ReplicaSet's events. Today's watch reads only pods' `Waiting` states, so with zero
  pods it loops forever. **[Certain]**
- **The program's own exception text survives.** The driver sets `terminationMessagePolicy: FallbackToLogsOnError`
  as a protected field, and the agent writes an unhandled-exception summary to `/dev/termination-log`. Docker
  already captures the last output lines (`ErrorMessages.WorkloadOutput`); `PlatformDetail.Output` stops the new
  contract from dropping them. **[Certain for today's Docker behaviour]**
- **Detail is sticky.** Kubernetes events expire after an hour by default, so the driver carries the last events
  forward while the reason is unchanged, and writes the first sighting to the event log.
- **A reconcile returns a list of faults**, not one error: a crash-looping container and a sidecar that cannot pull
  are two causes.

The example: the store tier of IdentityHub `identity` cannot pull its image. The fault rises from the workload to
the tier to the composite, and every hop keeps the platform's own words:

```mermaid
sequenceDiagram
    autonumber
    participant KL as kubelet
    participant KA as Kubernetes API
    participant KD as Kubernetes driver, in the RM
    participant WP as Workloads provider
    participant RC as Reconciler
    participant ST as Store
    participant HP as IdentityHub provider, owner
    participant API as RM API
    participant CLI as cohesion CLI
    KL->>KA: Pod identity-store-0 Waiting, reason ImagePullBackOff
    KL->>KA: Event Failed, pull acme-identity-store 401 Unauthorized
    KA-->>KD: watch event on label cohesion.assimalign.com/uid
    KD->>RC: enqueue workloads/identity.store
    RC->>WP: ReconcileAsync identity.store, generation 3
    WP->>KD: ReconcileAsync with the workload view
    KD->>KA: read StatefulSet, pods, ReplicaSet and pod events
    KD->>KD: classify 401 as ImageUnavailable, NeedsChange
    KD-->>WP: observation Failed, one fault, platform detail verbatim
    WP-->>RC: result Failed with the fault list
    RC->>ST: workload status, operation step Rollout Failed, event
    ST-->>RC: change feed, owner of identity.store is identityHubs/identity
    RC->>HP: ReconcileAsync identity, child failed
    HP-->>RC: tier store not Ready, cause store tier
    RC->>ST: composite status and operation
    CLI->>API: GET identityHubs/identity
    API->>ST: read status, filtered by the caller's access
    API-->>CLI: Ready False, store tier ImageUnavailable, kubernetes ImagePullBackOff 401
```

What the API returns, at each level:

```jsonc
// GET …/Cohesion.IdentityHub/identityHubs/identity  (a reader without private/read)
"conditions": [ { "type": "Ready", "status": "False", "reason": "TierNotReady",
                  "message": "store tier: ImageUnavailable (kubernetes ImagePullBackOff: 401 Unauthorized)",
                  "source": "store tier" } ]          // the private child is named by its role, not its id

// GET …/Cohesion.Workloads/workloads/identity.store  (a reader with private/read)
"conditions": [ { "type": "Available", "status": "False", "reason": "ImageUnavailable", "observedGeneration": 3,
                  "message": "0/1 pods running: image registry.acme.example/acme-identity-store@sha256:41ab… cannot be pulled.",
                  "platform": { "name": "kubernetes", "reason": "ImagePullBackOff",
                                "object": "v1/Pod/acme-identity/identity-store-0",
                                "events": [ { "reason": "Failed", "count": 4,
                                              "message": "Failed to pull image …: 401 Unauthorized" } ] } } ]

// GET /environments/prod/operations/op-41
{ "id": "op-41", "target": ".../identityHubs/identity", "state": "Failed",
  "steps": [ { "name": "Validated", "state": "Succeeded" },
             { "name": "Planned", "state": "Succeeded", "detail": "6 children, store before web" },
             { "name": "store tier: Rollout", "state": "Failed", "error": { "code": "ImageUnavailable" } } ],
  "error": { "code": "TierNotReady",
             "details": [ { "code": "ImageUnavailable", "platform": { "name": "kubernetes", "reason": "ImagePullBackOff" } } ] } }
```

- **The operation is the verdict on one attempt; status is the current truth.** NeedsChange fails `op-41` at once.
  The reconciler keeps observing: if the registry credential is fixed and the pod starts, status turns Ready at the
  same generation while `op-41` stays Failed. **[Likely]**
- **Faults climb ownership edges.** A parent adds a cause and never copies or rewrites the platform detail.
- **A step ends `Succeeded`, `Failed`, `Held` or `Superseded`.** The last two are **[proposed]**, and neither is a
  failure. `Held`: the step's resource is under a hold, and the step names who holds it and until when. `Superseded`:
  a newer generation overtook the step before it finished. An operation that has a `Held` or a `Superseded` step and
  no `Failed` one ends `Succeeded`, so a deploy that reached a held resource is not a failed deploy (§10.5). §6.1 has
  both. An operation gains no member that says what a change made through the API changed, or what a deploy undid
  (§5.3). The `notices` of a PATCH's operation stay (§6.1).

### 5.5 The agent: how a running program talks to the RM

Today each platform ships an instance half that the program opts into, and on Kubernetes it publishes by writing a
Lease. v2 replaces all of that with one agent in the App kernel. **[Likely]**

- **Where it lives.** A library in `libraries/` that the App kernel carries (candidate name
  `Assimalign.Cohesion.Hosting.Agent` **[Guessing]**). Every `Sdk.<Area>` program and every generated tier
  program (§8.9) gets it with no package reference. Each area's hosting module wires it, so no root or feature
  library references hosting (COHRES004 unchanged).
- **When it runs.** Only when `COHESION_CONTROL_PLANE_ENDPOINT` is set. Unset means a plain, unmanaged program.
  There is no code in Program.cs.
- **What it does:**
  - reports started, ready, revision, and area conditions such as the store's `SchemaCurrent`;
  - writes an unhandled-exception summary to the platform's termination log;
  - long-polls for action invocations and posts their results. There is no inbound listener.
- **It never gates start.** The program runs from its environment, and reports in the background with retry. Until
  the first report, the RM shows `Unpublished`. Today's agent fails the program's start when the gateway does not
  answer within 60 seconds (Hosting.Kubernetes HK2) **[Certain]**, which would crash-loop every pod that restarts
  while the RM is being upgraded.
- **Its identity comes from the platform, never from its payload.** The token at `COHESION_BOOTSTRAP_TOKEN_PATH`
  proves which workload is calling:

| Platform | Token | What the RM checks |
| --- | --- | --- |
| kubernetes | A projected ServiceAccount token whose audience is the RM; one ServiceAccount per resource | `TokenReview`, then the bound pod's `cohesion.assimalign.com/uid` label must equal the uid being reported |
| docker | A per-container token the driver mints at create, signed by the RM's key, in the container's secret mount | Signature, then the container's labels read from the engine |
| inprocess | An in-memory token placed in the program's `AppEnvironmentScope` | Direct |

Why: today `KubernetesLeaseChannel` deserializes a manifest annotation and publishes it without checking the
writer, and every instance shares one Role with every verb on Leases. **[Certain]** Any pod in the namespace can
claim to be `identity` and give the RM its own endpoint, and the RM then sends that pod every later action call.
With the agent, the RM never dials an address an instance announced.

- **Readiness without the agent.** A stateful tier also serves a health port that answers 503 with the Database CS
  code while provisioning waits, so the gate in §8.8 is visible to the platform even when the RM is down.

---

## 6. Risks 5, 7 and 8, with examples

### 6.1 Risk 5: two desired-state channels

**What happens today.** The Web area turns a registered setting into a resource action. `cors` is the precedent:
`Web.Hosting.ApplicationModel` exposes the `cors` setting as the `cors` action. **[Certain]** When an operator invokes
it, the gateway records the write and restores it on every new instance (G38). **[Certain]** So the desired CORS
policy lives in two places: the program's code, and the gateway's private record.

```mermaid
sequenceDiagram
    autonumber
    actor Op as Operator
    actor Dev as Developer
    participant GW as Gateway, today
    participant I as orders-api instances
    Op->>GW: invoke action cors, origins shop.acme.example
    GW->>GW: record the write outside the model, G38
    GW->>I: apply to running instances
    Note over I: prod now runs origins shop.acme.example
    I->>I: pod restart
    GW->>I: restore the recorded write to the new instance
    Dev->>GW: deploy, same image, Cors origins setting changed to www.acme.example
    GW->>I: start with www.acme.example, then restore shop.acme.example over it
    Note over I: code says www, prod runs shop, nothing visible says why
    Dev->>GW: deploy a new image
    GW->>GW: new revision drops the recorded action state, rule 3
    Note over I: the operator's change silently vanishes
```

The new-revision drop is platform rule 3. **[Certain]** That the snapshot wins over a changed setting within one
revision is my reading of G38 restore order. **[Likely]** Either way, nobody can answer "what CORS policy is prod
running?" from any document.

**What v2 does** (your rule of 2026-11-19, decision 34). Desired state has one place, the resource's `spec` in the RM,
and two ways to write it:

- **A deploy** is the application document from code, sent as the application PUT (`cohesion deploy`). It makes every
  resource the document declares exactly what the document says. A field the document leaves out goes back to its
  default, even if a PATCH had set it.
- **A PATCH** is a change of one resource's spec through the RM's API (§5.2): `cohesion set`, or the UI you will
  eventually build. It changes spec at once and holds until the next deploy of that application.

An action marked as patching spec, such as `scale`, is a PATCH that the RM sends for its caller (below). It is not a
third way. The mark is `PatchesSpec`, a list of the paths the action may write (§7.1), and its caller needs the
action, not `{type}/write` (decisions 38 and 41, §10.6).

A deploy overrides a PATCH and never fails because of one. The earlier draft kept an owner per spec field
(`metadata.managedFields`), answered 409 `FieldConflict` when two owners set one field and had a `--force-conflicts`
flag; all three are gone, with nothing in their place. Removing them is my consequence of your rule and not in your
words (§1). Azure Resource Manager states the reset of a left-out property
for a template, and names the opposite expectation: "A common misunderstanding is to think properties that aren't
specified in the template are left unchanged. If you don't specify certain properties, Resource Manager interprets the
deployment as overwriting those values. Properties that aren't included in the template are reset to the default
values." (https://learn.microsoft.com/en-us/azure/azure-resource-manager/templates/deployment-modes) **[Certain]** for
the quote. A resource provider can deviate from it: for a virtual network, "if the subnet property isn't included in a
PUT request, the existing subnets remain unchanged"
(https://learn.microsoft.com/en-us/azure/azure-resource-manager/bicep/scenarios-virtual-networks) **[Certain]**. The
rule here is uniform: every type resets every left-out field. Of a change made outside the template Azure says: "These
changes don't block the deployment."
(https://learn.microsoft.com/en-us/azure/developer/terraform/comparing-terraform-and-bicep) **[Certain]**. That Azure
keeps no owner per property is **[Likely]**: no page describes one. Here both are your decision.

```mermaid
sequenceDiagram
    autonumber
    actor Op as alice with write, UI or CLI
    actor CI as AppHost deploy
    participant RM as ResourceManager
    participant I as orders-api instances
    Op->>RM: PATCH orders-api spec.settings Cors Origins shop.acme.example
    RM->>RM: admit as a PUT of the merged resource, generation 8 to 9
    RM-->>Op: 202 with operation op-61 and the cost, nothing about a later deploy
    RM->>I: rolling update, or live delivery if the type marks the setting live
    Op->>RM: GET orders-api
    RM-->>Op: Cors Origins shop.acme.example, applied, nothing about a difference from the document
    CI->>RM: what-if with the next document, which does not set Cors Origins
    RM-->>CI: Changes from code, orders-api Cors Origins back to its default, with the cost
    CI->>RM: PUT application document
    RM->>RM: generation 9 to 10, spec is what the document says, last deployed document replaced
    RM-->>CI: 202 with an operation whose steps name orders-api as changed
    RM->>I: rolling update, Cors Origins is unset
```

So a change made in the UI is real at once, lasts until the next deploy of that application, and is then undone unless
someone put it into the code first. Nothing in the diagram tells `alice` so, and nothing tells the deployer that the
line in step 8 comes from that PATCH and not from the pull request. On this one point v2 now does what today's gateway
does at a new revision: the change goes, and nothing tells the person who made it. What differs is that one GET says
what prod runs (below), and that the change goes at a known moment, the next deploy of the application. Had
the next document set `Cors:Origins` to `https://www.acme.example`, the deploy would have made it that value in the
same way, with no error. Decided by you on 2026-11-19: the PATCH takes effect and lasts until the next deploy, and the
deploy undoes it without failing (decision 34), and a deploy keeps and flags a volume that a PATCH grew (decision 37,
below). Decided by you on 2026-11-21, when you accepted decisions 35 and 38 as their rows in §15 are written: what a
deploy resets and what it leaves alone, the hold, and what a PATCH is and who may send one. Decided by you on the
evening of 2026-11-21: the RM keeps the last deployed document (the first sentence of decision 36). Decided by you on
2026-11-22 (decision card, "Tell them nothing", §1): the answer in step 3 says nothing about a later deploy, the
answer in step 6 lists no override, and neither the answer in step 8 nor the operation in step 11 has a heading or a
member of its own for what the deploy undoes. Still **[proposed]** in the diagram: that the answer in step 3 says what
the change costs, that the answer in step 8 shows the reset as a line under `Changes from code`, with no mark, that
the operation in step 11 names in its steps each resource the deploy changed (decision 36), and how a removed setting
reaches the program (decision 39). In the rest of §6.1 a **[proposed]** mark means that the sentence rests on decision
36 or 39, or says more than the row of decision 35 or 38 does. Those parts are mine and wait for your word.

The roles design of 2026-11-21 changed who may send the PATCH of the diagram (decision 41, §10.6). `alice with write`
is one sender. The on-call group of orders is now another: it holds Operator, Operator holds `{type}/settings/write`,
and `Cors:Origins` is an operable key, because the Web provider lists `Cors:*`. The same group cannot change the
project or the image with a PATCH, and a PATCH that touches an operable key and one other path is refused whole.

- **One document answers "what is prod running".** `GET` of the resource `orders-api`
  (`…/providers/Cohesion.Web/applications/orders-api`) shows the value and whether it is applied
  (`observedGeneration`). It does not say that the value differs from the last deployed document, who changed it or
  when (decided by you, 2026-11-22). The PATCH addresses the same resource: `orders-api` is a
  `Cohesion.Web/applications` resource **[proposed]** (§4.2), and its private workload follows it.
- The instance's agent never writes spec. What it reports is observation.
- A setting change rolls the workload by default. A type may mark a setting as live (the Web provider would mark
  `cors`), and the agent then delivers the new value without a restart. **[Guessing]** on the live-delivery details.
  Live says how a change is delivered. Operable says who may make it (§10.6). The two marks are separate: an operable
  key that is not live restarts the workload, and the answer to the PATCH says so.
- Instance actions remain only for imperative work: rotate, flush, re-index. They return a result and change no
  desired state, so a deploy has nothing of theirs to undo. A few actions do leave something behind (`scale`,
  `approve-schema-change`, `pause`), and the rule below says where.

**What a deploy resets, and what it leaves alone** (decision 35, decided by you on 2026-11-21). A deploy writes
`spec`. It never writes `metadata.hold`, `metadata.labels` or `status`. It resets spec, and only spec, of the
resources its document declares:

| What | Who writes it | What a deploy of the application does |
| --- | --- | --- |
| `spec` of a resource the document declares | A deploy, a PATCH, and an action marked as patching spec | Replaces it with the document's, which undoes every override on it |
| A resource the document declares that does not exist | A deploy | Creates it. One that was deleted through the API comes back, with a new uid (§10.2) |
| A resource the last deployed document declared and the new document does not | A deploy | Deletes it, after the checks of §10.6. A deploy deletes nothing else. Removing a declaration is a deletion, and so is renaming one (below) |
| A declared authorization entry: a `Lock`, a role assignment or an `AllowBind` name in the document | A deploy | Creates, changes and removes it with the document. One that someone removed through the API comes back. One exception: a deploy whose document drops a lock it declared is refused unless an Owner sends it or removed the lock first (§10.6) |
| A role definition the document declares (since 2026-11-21, decision 43) | A deploy. Nobody writes one through the API | Creates, changes and removes it with the document, after the subset rule at definition, and the document's own assignments follow it (§10.6) |
| An API-made authorization entry: a lock, a role assignment, a bind grant or a deny | A principal, through the API. An assignment made there names a predefined role (decision 43) | Nothing, unless the deploy deletes the resource the entry sits on: the entry then goes with it (§10.6) |
| `metadata.hold` | The actions `pause` and `resume`, and the hold's expiry | Nothing. The document's spec is stored and waits |
| `metadata.labels` | **[proposed]** A PATCH of the resource (§5.2) | Nothing. No AppHost member writes a label today. If the surface gains one, a label needs an origin per key, as an authorization entry has |
| `spec` of a private child | The reconciler, from its owner's plan. During a hold, the holder too, while it still holds `pause` on the resource and holds `private/read` there (§10.5) | Nothing of its own. The child follows its owner's spec and never carries an override (§7.1) |
| `status` | The RM and providers | Nothing |

- **The hold.** The break-glass pause is not a spec field, because a deploy would reset it. It is a hold on the
  resource, `metadata.hold`, which only the action `pause` sets and only the action `resume` or its expiry lifts. A
  deploy to a held resource stores the document's spec and reconciles nothing under it. §10.5 has the rest: who may
  invoke the two actions, what the hold lets its holder do, and how it ends.
- **Authorization entries.** A lock, a role assignment, a bind grant and a deny each record where they came from. A
  deploy creates, changes and removes only the entries its own document declared, and it never touches an API-made
  entry. §10.6 has the rule in full, with the one exception for a dropped lock. A role definition records its origin
  in the same way, and a deploy writes only the roles its own document declares (§10.6, decision 43).
- **What an action leaves behind.** An action's lasting effect lives in one of three places, and the catalog says
  which. The platform, shown as status: a restarted workload, a rotated credential. A record the RM owns, which no
  deploy and no PATCH writes: an approved schema hash with who approved it, in status
  (`status.approvals.schemaChange`, §8.11), and the hold that `pause` sets and `resume` lifts, in `metadata.hold`
  (§10.5). Or spec: the action is then marked as patching spec, what it leaves is an override, and the next deploy
  undoes it. The mark is `PatchesSpec`, and it lists the paths the action may write (§7.1, decision 41). Nothing is
  kept in a private record, which was the defect of G38 above.
- **What the RM decides once and must remember is status, never spec.** The RM and providers never write the spec of
  a resource that a document declares. The store tier's placement pin becomes `status.tiers.store.placement`, with
  its value and its source (§8.2, §8.8), so a document that leaves placement out never moves a store. A private
  child is not a declared resource: its spec is the output of its owner's plan, and the reconciler writes it (§7.1).
  **[proposed]** Since the second revision of 2026-11-22 that record has a third value, `shared`, with the source
  `AppHost`, for a hub whose declaration names a database (§8.2, decision 46). Which database a hub names is spec,
  because the document says it. The record of the choice is still status, and it is what keeps a store where it is:
  once the hub's data is initialized, which its first deploy does, a document that adds, removes or changes the
  database is refused with `PlacementImmutable` (§8.2, §8.11), so a document that leaves the database out moves no
  store either. That a deployed hub cannot switch between the two forms you decided on 2026-11-22 (decision card,
  "Yes, locked at first deploy"; §1). The record, the code, the moment and the refusal of another database stay
  **[proposed]**.
- **Undoing an override never takes more than write** **[proposed]**. On a resource that exists, the only API-made
  change a deploy undoes is a change of spec, and `{type}/write` is what a deploy needs on a changed resource anyway.
  A deploy also puts back what its document declares and someone removed through the API, a resource or a declared
  entry, and that takes what creating it took at the first deploy (§10.6). Whatever takes more than write to make (a
  lock, a deny, a hold, a Sensitive approval) is not spec, and a deploy leaves it alone.
- **What can still refuse a deploy** **[proposed]**. I read your rule as being about PATCHes of the spec of the
  deploying application's own resources. Other things made through the API can still refuse a deploy, as they refuse
  any write: a lock that denies the write or the delete; a deny; the environment's document, by its policy or by a
  parameter, a size or a class it no longer has; a bind grant that was removed; a reference from another application
  to a resource the deploy drops (409 `ResourceInUse`, whether that reference was declared or patched); and a
  reference whose target was deleted through the API and created again with a new uid (409 `RefTargetChanged`, §10.6).
  `what-if` names each of them before the deploy. That is access, policy and other applications, not a conflict with a
  PATCH of a resource the deploy declares. Two things were added on 2026-11-21 (§10.6). A role or an assignment that
  the document adds or changes can refuse the deploy, with `RoleEscalation`, `RolePermissionUnknown` or
  `RoleNotFound`, and that too is access. And a deny refuses a deploy only where it reaches `{type}/write` or
  `{type}/delete`: a deny of a narrower permission (`settings/write`, a part, an action) refuses only a request that
  relies on that permission, so it stops neither a deploy nor a caller who holds `{type}/write`.
- **Removing a declaration deletes the resource, and a rename is a removal.** A renamed `orders-db` is a deleted
  database and a new, empty one with a new uid, and the pipeline may do it, because Application Deployer holds
  `{type}/delete`. Three things this document already has stand in the way. A lock that the document declared on the
  resource refuses that deploy unless an Owner sends it (§10.6). A reference from another application refuses it as
  in use (§6.2). A `Retain` volume survives its owner as an orphan (§8.11). Nothing else does: no type is locked by
  default, an AppHost cannot declare a rename, and a deploy cannot detach a resource and keep it. **[proposed]**
  `what-if` lists the deletion under `Changes from code` (decision 36).

**What the RM keeps, and what it reports** (decision 36). That the RM keeps the last deployed document you decided on
2026-11-21 (§1). On 2026-11-22 you decided what it reports about a change made through the API. It tells whoever
makes the change nothing about a later deploy undoing it, nothing lists the change, and no pipeline has a gate
(decision card, "Tell them nothing", §1). What `what-if` and a deploy print about every change is **[proposed]**, and
a bullet below says so where it applies.

- **The last deployed document** (decided by you on 2026-11-21). For each application the RM keeps the last deployed
  document, as emitted. **[proposed]** for the details that follow. "As emitted" is the last admitted document with
  references unresolved, no defaults filled in, at its own apiVersions (decision 39 holds that rule for defaults and
  references). It is kept with its hash, the principal, the time and the operation (§5.3). The deploy's transaction
  replaces it. The migrate task of §9.6 converts it and keeps the hash of what was emitted. It never holds a secret
  value.
- **An override** is a difference between a resource's spec and the last deployed document of its application. Maps
  and named lists are compared by key. It can only come from a write to spec through the RM's API: a PATCH, or an
  action marked as patching spec. The word stays in this document, and the RM does nothing with it: it does not
  compute, store, count, list or report overrides. That nothing lists one you decided on 2026-11-22, and the rest is
  my consequence (§1). Whoever may read both can compare them: the GET of the last deployed document and the GET of
  the resource (§5.2). A UI that wants to show the difference has to make that comparison itself. Reading the document
  takes read on every resource it declares (§5.2). So someone who may change one resource and no more, through a part
  or through one type's role, may not be able to see that it differs from the code.
- **Deploying the same document again undoes every override** **[proposed]**. A deploy compares its document with the
  stored spec, never with the last deployed document, so the RM never skips a document because it equals the last one.
  That is how to go back to code, and it means that running a pipeline again is not harmless to an override. A
  resource whose stored spec already equals the document is not a changed resource: it keeps its generation and its
  `etag`, the deploy needs no `{type}/write` on it, and a lock on it does not stop the deploy (§10.6). One override is
  undone without a deploy by a PATCH that sets the path to the value the last deployed document has there, or to
  `null` for a key the document leaves out. Spec then equals the document at that path, and the override is gone. That
  PATCH is checked like any other (§10.6): it takes `{type}/write`, or the part that covers the path. At an operable
  key `{type}/settings/write` is enough, a `null` included, so an Operator may reset another person's override there
  (**[proposed]**, the fine print of §10.6, decision 45).
- **`what-if` and a deploy still say what the deploy does to each resource** **[proposed]**. Nothing on a line says
  that it resets a change made through the API, so a deployer sees a line that the pull request did not write and
  cannot tell where it came from. This bullet is what remains of the proposed `what-if` layout of decision 36, and it
  is my consequence of your answer of 2026-11-22, not in your words (§1). `what-if` compares the new document with
  what is stored now. For spec that is each resource's spec as it is, a change made through the API included. So a
  deploy that resets such a change shows the reset as one more line under `Changes from code`: the resource, the path,
  what it becomes (the document's value, or "back to its default" when the document leaves the path out) and what
  applying it costs (`live`, `restart` or `outage`). The line has no mark, no author and no time. Every line under
  `Changes from code` carries its cost in the same way. The deploy's operation names in its steps each resource the
  deploy changed, as before. Two reasons. A `what-if` that left the line out would print no change in front of a
  deploy that restarts a program or takes a store through an outage. And it is what Azure's what-if does, which
  compares the template with the live resource and does not say who made a change (the table at the end of this
  section has its words). §1 states the other reading, which is still yours to choose.

| Where | What it says |
| --- | --- |
| The answer to a PATCH | Nothing about a later deploy undoing it (decided by you, 2026-11-22). **[proposed]**, as it was: what applying it costs (`live`, `restart` or `outage`); and, if an output changes, the applications that read it and the number of their resources that restart, by name and count only. For a field its type marks one-way the answer of `cohesion set` ends with "The next deploy of orders cannot undo this. Change the code to 100Gi." (below), which is now the only sentence about a deploy in a PATCH's answer. `whatIf` of a PATCH gives a UI the same before it saves (§5.2), and the answer to an action marked as patching spec follows the same rule |
| `GET` of a resource | The spec as it is, and `observedGeneration` says whether it is applied. Nothing in the answer lists what differs from the last deployed document, who changed it or when (decided by you, 2026-11-22) |
| `GET` of the application | **[proposed]** Its resources. It counts no overridden resources and lists no resource that someone deleted through the API (decided by you, 2026-11-22) |
| `what-if` | **[proposed]** `Held` first, when a resource is held: who, why and until when. Then two headings, in this order: `Changes from code` and `Changes from the environment or the type`. Decided by you, 2026-11-22: no heading lists what a deploy undoes. **[proposed]** `Changes from code` holds every difference between the new document and what is stored now, each with its cost, but for a one-way field that a PATCH moved, which is under `Cannot be undone` only (below). So the reset of a change made through the API is a line there like any other, and so is the creation of a declared resource that someone deleted through the API. Since 2026-11-21 `Changes from code` includes the roles, the declared assignments and the operable keys that change (§7.5). Then the notices that apply: `Not in code` and `Cannot be undone` |
| The deploy's operation | **[proposed]** The same afterwards, in its steps. They say, for each resource the deploy changed, created, deleted or found held, what the deploy did and under which heading or notice, and `cohesion deploy` prints the list from them. The operation keeps no separate list of what the deploy undid and no value that a resource had before (decided by you, 2026-11-22) |

Under `Changes from code`, each line names the resource, the path, what it becomes and what applying it costs: `live`,
`restart` or `outage` (**[proposed]**). A line that resets a change made through the API looks like every other line.
`what-if` shows the value a resource has now only to a caller that holds `{type}/read` on that resource. A secret is
never shown: spec holds a reference, not the value. That holds for a secret the document declares, and a PATCH may not
put a literal in its place (below). A literal that someone types into any other setting is stored and shown as typed,
to whoever may read the resource. If an output changes, the line names the applications that read it and counts their
resources that restart, by application name and count only, because the deployer may not be allowed to read them. A
resource that the document declares and someone deleted through the API is created again by the deploy and is listed
as a creation, with nothing about who deleted it or when. `Cannot be undone` is the one-way field below. The notice
means that this deploy cannot undo an earlier PATCH. It does not mean that the deploy does something that cannot be
reversed. The two operations of the diagram follow, as the RM returns them.

```jsonc
// GET /environments/prod/operations/op-61: the PATCH that alice made. Who sent it and when is kept as for every
// operation (§5.3), as `principal` and `at`. What it changed, and the value before, is not
{ "id": "op-61", "target": ".../orders-api", "state": "Succeeded", "principal": "alice",
  "at": "2026-12-03T02:14:09Z" }
```

```jsonc
// GET /environments/prod/operations/op-64: the next deploy of orders. Its steps name orders-api as changed, and
// nothing in them says that the change undid a PATCH. The wording of a step is [proposed]
{ "id": "op-64", "target": "/environments/prod/applications/orders", "state": "Succeeded",
  "steps": [ { "name": "Validated", "state": "Succeeded" },
             { "name": "orders-api: Rollout", "state": "Succeeded",
               "detail": "Changes from code: spec.settings.Cors:Origins back to its default" } ] }
```

The hold is the whole protection of a change made through the API against a deploy. Beside it stands what was always
true: a lock or a grant made through the API is not spec, and a type may mark a field as not patchable. A change that
must outlast a deploy has to be put into the code. Azure gives the same advice on the page quoted above: "Specify all
non-default values for the resource, not just the ones you're updating." **[Certain]** for the quote.

**What a PATCH is, and who may send one** (decision 38, which you accepted on the card of 2026-11-21 as its row in
§15 is written; who may send one is decision 41, decided by you the same day). A **[proposed]** mark below stands
where a bullet says more than the row of decision 38 does.

- **It is admitted as a PUT of the resource it would produce.** Stages 2 and 3 of §7.5 run on the merged spec: the
  environment's policy, the provider's `Validate`, the bind check and the reference rows. A PATCH that admission
  refuses stores nothing, and its errors are a deploy's. A failure after admission, such as the driver's preflight, is
  a failed operation on a stored generation, exactly as for a deploy. Admission repeats every rule of the AppHost
  surface on the document, because the RM never sees an AppHost's source (§7.5). So a PATCH is not a way around what
  the AppHost surface refuses. For a sender who holds `{type}/write` it can do nothing that a deploy by the same
  principal could not. A sender with a narrower right holds no write and need not be able to deploy at all: the holder
  of a part, the holder of `{type}/settings/write` at an operable key, and the caller of an action marked as patching
  spec. Such a sender changes what it could not deploy, through the same admission and only at the paths its right
  covers (below). **[proposed]** A PATCH may not put a literal where the last deployed document has a reference to a
  secret. Admission refuses it with `SecretLiteralRefused` and says to point the setting at another secret.
- **It is a JSON merge patch, and it honours `If-Match`.** **[proposed]** for two details that the row does not
  state: a UI always sends the `etag` it read, so it never saves onto a spec it did not show, and the application PUT
  takes none.
- **Who may send one** (decision 41; the names are mine and **[proposed]**, and what they do is decided). A holder of
  `{type}/write` may change every field that may be patched. Owner, Contributor and the Application Deployer hold it,
  and it is also what a deploy needs on each resource it changes. Anyone else needs, for every path the PATCH
  changes, a narrower right that covers that path: the part the field belongs to, or `{type}/settings/write` at an
  operable key of `spec.settings`. Operator holds `*/settings/write`, so a PATCH by an on-call group changes operable
  settings and nothing else. A part goes to whoever a role names it for: the group `orders-dba` grows the volume of
  `orders-db` through the custom role `orders-db-keeper` (below). One uncovered path refuses the whole PATCH with 403
  `PathNotPermitted`, which names each path and the permission it needs, and nothing is stored. §10.6 has the check
  in its six steps, and the rules for an operable key.
- **What a UI needs before it sends one** **[proposed]**. The catalog at `…/providers` (§5.2) says, for every field of
  a type, whether it may be patched, whether it is one-way, and whether a change is delivered live or takes a
  restart. Since 2026-11-21 it also says which part covers a field and which keys the provider lists as operable.
  The keys a resource's own declaration lists are `spec.operableSettings` of the last deployed document. A path is
  written with dots, and a key that itself contains a dot goes in brackets:
  `spec.settings["Logging:LogLevel:Microsoft.AspNetCore"]`. The PATCH's operation carries `notices`, each with a
  `code` and a message: `CannotBeUndone` for a one-way field. No notice says that a deploy will undo the change,
  which you decided on 2026-11-22 (§1). What the narrower rights cost a UI: it needs a page it does not have, which
  shows per resource the operable keys and who listed each.
- **The open point of 2026-11-19 is closed** (decision 41). The point was that no operations role held write, so
  neither an on-call group nor a DBA group could send a PATCH or change anything in a UI. Operable settings and parts
  close it: Operator holds `*/settings/write`, which reaches operable keys only, and a part's holder changes that
  part (§10.6). The permission I suggested on 2026-11-19, a blanket `{type}/settings/write` for every key of
  `spec.settings`, is withdrawn, because a setting can be a VPN route: BookStore's VPN gateway declares
  `["Peers:0:Routes"] = "10.20.0.0/16"` as a literal setting. What the closed form costs: someone has to list the
  keys, and a key nobody listed waits for a deploy or for a person with `write`.
- **Every spec field may be patched unless its type marks it as not patchable.** A type marks a field that defines
  what the resource is, such as a database's engine, and a PATCH of such a field is refused with `FieldNotPatchable`.
  A type also marks its one-way fields (below, where that mark is still **[proposed]**): the Database type marks
  `storage` as patchable and one-way. The default is open for two reasons. A closed default would make storage
  unpatchable in every type that did not mark it, which for such a type is the answer to decision 37 that you did not
  choose, and it would leave a UI little to change. Decision 37 does not imply the default: the default was mine, and
  you accepted it with decision 38. What it costs: a provider that forgets a mark exposes that field to anyone with
  `{type}/write`. The open default is for a holder of `{type}/write` only. The narrower rights are closed by default:
  a field in no part and a key nobody listed take `{type}/write` (decision 41). `spec.operableSettings` is itself
  marked as not patchable, so nobody widens the list with a PATCH.
- **Scale.** With a range, such as `Scale.Between(3, 10)`, the range is spec and the current count is status. The
  `scale` action raises or lowers the range's minimum, inside the range of the last deployed document, and the
  autoscaler keeps working above it. The action patches spec for its caller, so what it leaves is an override, and
  the next deploy undoes it. Without an autoscaler the count is the range's minimum. With a fixed count, such as
  `Scale = 2`, the declared range is that one number: the action has nothing to choose and is refused with a message
  that says so. Changing a fixed count takes `{type}/write`, which is a PATCH, or the code. Since 2026-11-21 the
  catalog says what the action writes (decision 41, §7.1): `scale` lists one `PatchesSpec` path, the minimum of the
  declared range, so it works without `{type}/write` and can write nothing else. It is marked `Operate`, so Operator
  holds it.
- **Settings** **[proposed]** (decision 39). For a setting the document leaves out, the default is "the key is absent
  and the program decides". When a deploy removes a live setting, the removal is delivered as "unset". The type says
  whether unset is live. If it does not, the workload restarts, so a deploy with no code change can restart a
  workload, and `what-if` prints that cost.

**A volume that a PATCH grew: decided by you, 2026-11-19 (decision 37). Every other one-way field: [proposed].**
`orders-db` declares `Storage = "50Gi"`. The disk fills at night, and someone with write on the database, `alice`,
grows it to 100Gi with a PATCH. The Kubernetes driver expands the volume claim. The next deploy says 50Gi, and a
volume claim cannot shrink. The deploy cannot undo that PATCH, and a deploy that failed because of it would break the
first half of your rule: for a field the platform cannot move back, the two halves cannot both hold. A decision card
put that case to you, and you chose "Deploy passes, keeps 100Gi, flags it". So the deploy passes, the applied value
stays, and the resource and `what-if` flag the difference until the code says 100Gi. The two answers you did not
choose, each with its price:

- **The deploy fails until the code says 100Gi.** That breaks the rule that a deploy never fails because of a PATCH,
  and one PATCH at night would block every later deploy of the application. It is nonetheless what Azure does with a
  change a resource cannot take (the table at the end of this section). On this one point the answer you chose is not
  the Azure rule.
- **A one-way field cannot be patched.** Growing a full disk at night would then take a merged pull request and a
  deploy.

What the answer you chose costs: for such a field, what runs stays ahead of the code until someone changes the code,
and a condition and one printed line are all that say so. The code can no longer rebuild what runs: a new environment
built from the same code gets 50Gi. **[proposed]** Once the code says 100Gi, a revert to a commit that says 50Gi is
refused whole, with `OneWayFieldLowered`, until the revert keeps 100Gi (below).

Who may send that PATCH changed on 2026-11-21 (decision 41, §10.6). `alice` holds write on the database. A DBA group
that holds `Roles.Database.Operator` still cannot send it: `Cohesion.Database Operator` does not hold
`storage/write`, because growing a volume costs money and cannot be undone, and that is a default you kept. The
group `orders-dba` sends it through the custom role `orders-db-keeper`, which the orders AppHost defines (§11.2): the
role is `Cohesion.Database Operator` plus the part `Cohesion.Database/databases/storage/write`. The PATCH of
`storage` by the part's holder is admitted and carries the notice `CannotBeUndone`, and the part covers no other
field of the database. What it costs: the part has no ceiling of its own, so the environment's policy is the only
limit on what a holder may grow, and the Database provider has to declare the part first.

What the card did not ask is **[proposed]** and waits for your word:

| What the card did not ask | My proposal **[proposed]** |
| --- | --- |
| Whether the answer holds for a one-way field other than a volume's size | It does. The other one this document has is the store's artifact once its data is upgraded (§8.11) |
| How a type says that a field is one-way | A type marks its one-way fields, as it marks a field that may not be patched (above). Placement is not one, because no PATCH can move it, and an applied schema is not a spec field (§8.11) |
| What spec holds | Spec takes the document's value, 50Gi, while the applied value, 100Gi, stays. The deploy's operation succeeds. The RM records the applied value in status, as `status.applied.storage`, and a plan never asks the platform for less than it, so a claim that is lost and created again gets 100Gi and not 50Gi |
| What the flag is called | The condition `AppliedAheadOfCode` with the reason `OneWayField`, on the resource. Its wording is below |
| What `what-if` and the deploy print | The notice `Cannot be undone`, with "change the code to 100Gi" |
| Where such an override is listed | Under `Cannot be undone` only. It is not a line under `Changes from code`, although spec takes the document's value: the applied value stays, so the deploy rolls nothing out, and the notice says so. The answer to the PATCH has already said that the next deploy cannot undo it |
| How long the flag lasts | It has no deadline. It repeats in every `what-if` and every deploy until the code says 100Gi |
| A document that itself lowers such a field, with no PATCH involved | Decision 37 covers a field that a PATCH moved: the last deployed document said 50Gi, the applied value is 100Gi, and the new document says anything below 100Gi, 30Gi included. Admission tells the two cases apart by the last deployed document. Where the applied value is above that document's value, a PATCH or an action moved the field, and the deploy passes and flags. The same holds where the RM has no last deployed document for the application, because it then cannot tell that the code ever asked for the applied value. Where the last deployed document itself said 100Gi and the new one says 50Gi, the code asks for something that cannot be done. Admission refuses that document with `OneWayFieldLowered`, as it already refuses a store downgrade (`StoreDowngradeRefused`) and a placement change (`PlacementImmutable`). That refusal has nothing to do with a PATCH, so the rule that a deploy never fails because of a PATCH stands. A document at or above the applied value is neither case: after `rollback-store` or `restore` the applied artifact is the older one, and a document that names it is admitted (§8.11) |

```jsonc
// The condition on orders-db after that deploy. Its name and wording are [proposed]
{ "type": "AppliedAheadOfCode", "status": "True", "reason": "OneWayField",
  "message": "spec.storage: declared 50Gi, applied 100Gi. Change the code to 100Gi." }
```

**The remaining rulings.** A ruling that the row of decision 35 or 38 in §15 states is decided since 2026-11-21, when
you accepted both rows as written: nothing is created through the API inside an application, no resource moves
between applications through the API, and what the route table gains for a UI. A ruling that rests on decision 36 or
39, or that says more than a row does, is **[proposed]**. One row is the exception: the gate for pipelines, which you
decided on 2026-11-22.

| What it settles | The ruling | More in |
| --- | --- | --- |
| Defaults | **[proposed]** Spec and the last deployed document hold only what was declared. A default is never written into either, a conversion by `migrate` excepted (§9.6). The effective value is computed and printed with its source. A type's default is fixed for an apiVersion, and changing one takes a new apiVersion, which only a document emitted at that apiVersion selects: an RM upgrade keeps every effective value (§9.6). That is my recommended answer to the open question of §11.4, which stays yours to decide | §9.6, §11.4, decision 39 |
| Parameters and secrets | **[proposed]** They are stored as references, in spec and in the last deployed document, with rows in the reference index. A change of the environment's value reconciles its readers at once and does not touch their spec | §6.2, decision 39 |
| The environment's own document | **[proposed]** It is one more document under the same rule, with its own last deployed document. Since your answer of 2026-11-22 the same rule includes saying nothing, which is my consequence and not in your words (§1): nothing lists a change made to the environment through the API. No route returns the environment's last deployed document, so the API offers nothing to compare the environment with. `environment apply` and its `what-if` list what the change reaches. A parameter or a secret reaches its readers at once, and they are listed from the reference index. A size or a class reaches at once every resource whose plan it changes: the RM plans each resource again and lists the applications and the number of resources whose plan differs. The default placement of a stateful tier reaches no store that exists, because its placement is a record in status (§8.11). Policy is checked at admission only: a tighter policy touches nothing that is admitted, and it refuses the next deploy or PATCH that breaks it. A change of `groups` is an application move and needs that move's checks (§10.6). A change that removes a parameter, a size or a class that a stored spec uses is refused, naming the applications. A PATCH of the environment answers with what the change reaches, and it says nothing about the next `environment apply` | §4.3, §5.2, decision 39 |
| Creating through the API | In the first version nothing is created through the API inside an application, authorization entries excepted. Resources come from documents, and a UI changes and operates what exists. No role is defined through the API either: a role definition comes from a document or from the access file (decision 43) | §5.2, §10.6, decision 38 |
| Moving a resource between applications through the API | Not in the first version | §10.6, decision 38 |
| Two writers at once | **[proposed]** The application PUT is one transaction and takes a lease per application, so deploys of one application are serial. A step that a newer generation overtook ends `Superseded`, not failed | §5.4, decision 36 |
| A deploy that fails half way | **[proposed]** Admission is all or nothing, so every override is undone in desired state at once, whatever the rollout does afterwards. There is no automatic rollback. Putting an override back is a new PATCH, and nothing has kept the value it had | §9.7, decision 36 |
| The cost of an undo | **[proposed]** Undoing an override is planned like any other change and passes the same gates: the backup before a store upgrade, and schema changes that wait for approval | §8.8, §8.11, decision 36 |
| A gate for pipelines | None (decided by you, 2026-11-22). I had proposed `cohesion deploy --fail-on-overrides`, a check in the CLI that sent nothing if an override would be undone, and it is not built. Neither the server nor the CLI refuses a deploy because of an override | §1, §11.1, decision 36 |
| The local run | **[proposed]** A local run is a deploy of the application and of each stand-in, so a change made through the local API does not survive the next run. An override is a difference between spec and the document, never between declared and effective: one instance in process is not an override | §11.3, decision 39 |
| Drift and labels | **[proposed]** An override can only come from a write to spec through the RM's API. A change made on the platform directly is drift, and §7.6's rules for the driver stay. `metadata.labels` are set by a PATCH of the resource (§5.2), and a deploy never touches them. No AppHost writes a label, and a label declared in code would have to follow the deploy rule | §7.6, decision 35 |
| Lists and maps | **[proposed]** For a list or a map the document leaves out, the default is the type's default, usually empty. A map the document writes, such as `Settings`, replaces the stored map whole. Every child has one place of declaration: one resource per exposure, egress rule, policy and budget | §7.10, decisions 32 and 39 |
| What a UI needs from the API | The route table is the whole management API. It gains a GET of the last deployed document, list routes, and `whatIf` of a PATCH. Since 2026-11-21 it also has two read routes for role definitions (decision 43) | §5.2, decisions 38 and 39 |

**Where this follows Azure, and where it does not.** You named the Azure rule, so this table says part by part what is
Azure's and what is not. The first two parts are your decision, and so is the ninth for a volume. Since 2026-11-21 so
are the parts that the rows of decisions 35 and 38 in §15 state, the last part, which is decision 41, and in the fifth
part that the RM keeps the last deployed document (the first sentence of decision 36). Since 2026-11-22 the fifth and
the sixth part also follow your answer of that day, that nothing lists a change made through the API. That the RM
therefore computes no override, and that no line of `what-if` names who made a change, are my consequences (§1). A
part that rests on the rest of decision 36, or that says more than a row does, is mine and is **[proposed]**.

| Part | Azure | Here |
| --- | --- | --- |
| A field the document leaves out | It goes back to its default (quoted above). **[Certain]** | The same. Decided by you (decision 34) |
| A change made outside the code | It never blocks the next deployment (quoted above). **[Certain]** | The same. Decided by you (decision 34) |
| A lock or a role assignment made through the API | Left alone, **[Likely]** by inference: both are extension resources, separate from the resource they sit on, and even complete mode does not delete them when the template leaves them out (https://learn.microsoft.com/en-us/azure/azure-resource-manager/templates/deployment-complete-mode-deletion) | The same, and it also holds for a bind grant and a deny, which the inference does not reach. Decided by you (§10.6, decision 35) |
| What a deploy deletes | Incremental mode "leaves unchanged resources that exist in the resource group but aren't specified in the template" (the deployment-modes page quoted above). Of a deployment stack: "If you remove a resource from the template, it can be detached or deleted based on the specified actionOnUnmanage behavior of the deployment stack." Its default is to detach: "By default, deployment stacks detach and don't delete unmanaged resources when they're no longer contained within the stack's management scope." (https://learn.microsoft.com/en-us/azure/azure-resource-manager/bicep/deployment-stacks) **[Certain]** for the three quotes | Not Azure's default. A deploy deletes what the last deployed document declared and the new one does not, which a stack does only when it is set to delete. Nothing is detached. Decided by you (decision 35) |
| What a deploy compares with | Azure keeps each deployment's template in a history, and an ordinary deployment compares nothing with it: "Bicep doesn't store state. Instead, Bicep relies on incremental deployment." (the Terraform and Bicep comparison page quoted above) **[Certain]** for the quote. Only a deployment stack keeps a baseline: "When you create or update a stack, Azure evaluates what-if for that stack at that moment and stores the result as a baseline." (https://learn.microsoft.com/en-us/azure/azure-resource-manager/bicep/deployment-stacks-what-if-noise-reduction) **[Certain]** | Not Azure's. The RM keeps the last deployed document of each application (decided by you on 2026-11-21, the first sentence of decision 36). It computes no override from that document, because nothing lists a change made through the API (decided by you on 2026-11-22) |
| `what-if` | It "compares your Bicep file or Azure Resource Manager template (ARM template) against the current state of your resources and reports every difference it finds" (the noise-reduction page above), and "It reports what differs, but not who or what made the change." (https://learn.microsoft.com/en-us/azure/azure-resource-manager/bicep/deployment-stacks-what-if) **[Certain]** for both | **[proposed]** The same on both points, with one limit. `what-if` compares the new document with what is stored now, which for spec is each resource's spec as it is and not what runs, so drift is not in it (§7.6). It does not say who made a change (decision 36), which is my consequence of your answer of 2026-11-22 (§1) |
| Labels | "The tags you apply through a Bicep file will replace any existing tags on the resource." (https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/tag-resources-bicep) **[Certain]** | Not Azure's. No deploy touches `metadata.labels`. Decided by you (decision 35) |
| A pause | Azure has no hold. Its nearest tool is a ReadOnly lock, which stops the pipeline's update too, **[Likely]** by inference from "ReadOnly means authorized users can read a resource, but they can't delete or update it." (https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/lock-resources) | Not Azure's. A hold lets the deploy pass and stops only the reconcile. Decided by you (§10.5, decision 35) |
| A change a resource cannot take | The deployment fails: "If you try to update the location or type of an existing resource, the deployment fails with an error." (the deployment-modes page quoted above) **[Certain]** for location and type, **[Likely]** for a disk's size, which that page does not name | Not Azure's. For a volume that a PATCH grew the deploy passes and flags, decided by you (decision 37). **[proposed]** A document that itself lowers such a field is refused, as in Azure |
| Keeping changes out | A deployment stack can deny them. Its deny settings define "the operations that are prohibited on the managed resources to safeguard against unauthorized security principals attempting to delete or update them" (the deployment-stacks page above). **[Certain]** | Access does it, path by path (decision 41, §10.6). A PATCH takes `{type}/write`, or for every changed path a narrower right that covers it. With a PATCH, Operator may change operable settings and nothing else, and a deny of `settings/write` at the environment or a group closes even that. Azure's nearest right is a separate permission for a web application's settings, quoted in §10.6 |

One more difference is in how often a deploy runs, and no page states it. Here every release of an application is a
deploy of its whole document (§11.1), so an override usually lasts until the next merge reaches the pipeline.

**The 24 cases.** Twenty-four cases were tried against decisions 33 and 34 with nothing added to them. The table says
what the rule alone did in each case, how much that weighs, and where the ruling that settles it is. A blocker is a
case in which the rule could not stand without a ruling. Of the rulings in the last column, you decided decision 37
for the volume on 2026-11-19 and accepted decisions 35 and 38 on 2026-11-21, as their rows in §15 are written. The
rulings of decision 39 and of decision 36 are **[proposed]** and wait, but for two parts of decision 36: its first
sentence (the RM keeps the last deployed document, decided by you on 2026-11-21) and what the RM says about a change
made through the API (nothing about a later deploy undoing it, decided by you on 2026-11-22). The rows record what the
rule alone did on 2026-11-19.

| # | Case | What the rule alone did | Weight | Settled in |
| --- | --- | --- | --- | --- |
| 1 | A break-glass pause on a composite, then a routine deploy | The pause was a field of spec that the document leaves out, so the deploy ended it and the reconcile rewrote the child under repair | Blocker | The hold: §10.5, decision 35 |
| 2 | A lock set through the API on a resource whose declaration has none | Read one way, the deploy removed the lock without a word. Read the other way, it failed on a lock the pipeline may not delete | Blocker | An entry's origin: §10.6, decision 35 |
| 3 | A role assignment made through the API | The next deploy, or the next `access apply`, removed the incident team's grant, or was refused by the escalation rule | Blocker | §10.6, decision 35 |
| 4 | A bind grant added through the API for another application | The owner's next deploy removed the grant, and the other application's edge broke at a distance | Blocker | §10.6, decision 35 |
| 5 | A live setting changed from a UI, then a deploy | The undo is the rule. Undefined: what the default of a setting is, how its absence is delivered, and what stops a pipeline | Major | Settings, and since 2026-11-22 no report and no gate: §6.1, §11.1, decisions 36 and 39 |
| 6 | An instance count changed from a UI | Undefined: whether the current count is spec or status, and what `scale` writes | Major | Scale: §6.1, decision 38 |
| 7 | A resource created through the API inside an application | It cannot happen with the route table as it is. With a create route, the next deploy deleted the resource | Major | §5.2, decision 38 |
| 8 | A declared resource deleted through the API | It stays deleted until the next deploy, and nothing says so | Minor | The next deploy creates it again, and since 2026-11-22 neither `what-if` nor the deploy says who deleted it: §6.1, decisions 35 and 36 |
| 9 | A composite's private children and its tier fields | A PATCH of a store-tier field is an outage, and so is its undo by a web-only release. A 409 told a caller that a private child exists | Major | §7.1, §8.11, decisions 35 and 36 |
| 10 | Actions that change no desired state | An approval, a pause or a scale kept in spec is removed by the next deploy | Major | Where an action leaves its effect: §6.1, §7.1, decision 35 |
| 11 | A PATCH that arrives while a deploy is in flight | Four things were unstated: the transaction, the overtaken step, `If-Match`, and two deploys at once | Minor | §5.4, §6.1, decisions 36 and 38 |
| 12 | A deploy that fails half way | Every override is undone in desired state at once, while production still runs the overridden value | Major | §5.4, §6.1, decision 36 |
| 13 | The local run | Nothing was wrong. One instance in process must not count as an override | Minor | §11.3, decision 39 |
| 14 | The environment's own document changed through the API | The environment had no write route, and nothing said whether the rule covers it | Major | §5.2, §6.1, decision 39 |
| 15 | A type's default that changes between two provider versions | A resource that nobody touched moved | Major | §6.1, §9.6, decision 39 |
| 16 | Fields that the provider or the RM fills in itself | The placement pin was in spec, so every deploy sent it back to its default: a deploy failed, or data moved | Blocker | Placement in status: §8.2, §8.11, decision 35 |
| 17 | Whether the difference from the last deployed document is enough | It is, on conditions: spec holds only what was declared, maps are compared by key, both sides are at one apiVersion, and the same document again is not skipped | Major | §5.3, §6.1, §9.6, decision 36 |
| 18 | Parameters and secrets resolved at admission | A new value of the environment reached a reader only at that application's next deploy, or every parameter read as an override | Major | §6.2, decision 39 |
| 19 | Who may send a PATCH, and a pipeline that undoes someone with more rights | Consistent for spec. Not for what took more than write to make: a lock, a grant, a deny, an approval | Major | §6.1, §10.6, decisions 35, 38 and 41 |
| 20 | A PATCH on a resource that another application reads | Not undefined. The cost of the undo lands on applications that neither made the change nor deployed | Major | §6.1, §7.5, decision 36 |
| 21 | A volume that a PATCH grew, then a deploy | The two halves of the rule cannot both hold: the deploy fails because of a PATCH, or data is lost | Blocker | Decided by you: decision 37, §6.1 |
| 22 | A PATCH that sets what no document would be admitted with | Admission was defined for a PUT only, so a PATCH was a way around it | Major | §6.1, §7.5, decision 38 |
| 23 | A resource moved between applications through the API | Two documents contradict the move, and each next deploy does the wrong thing | Major | §10.6, decision 38 |
| 24 | A change made on the platform directly, and labels set from a UI | Neither was wrong. Both were unstated | Minor | §7.6, decision 35 |

### 6.2 Risk 7: who reconciles the consumers when an output changes

**The scenario.** `orders-db` rotates its credential, so its output `connectionSecret` moves from version 6 to
version 7. Three resources consume it through `$ref`:
- `orders-api` (same application);
- `billing-worker` (application `billing`, holding `bind` on `orders-db`);
- `reports-job` (application `reports`).

The old credential is revoked after a 15-minute grace period.

**Without a reverse index.** The reconciler knows that `orders-db` changed. Nothing tells it who depends on it,
except scanning every resource's spec for refs on every change (cost grows with the whole environment), or a
periodic full resync. With a 10-minute resync, a consumer can still hold version 6 when it is revoked, and fails
authentication until the next pass. **[Likely]**

**With the reverse index.** Every resolved `$ref` is a row `(fromUid, toUid, path)`, written when a document is
admitted:

```mermaid
sequenceDiagram
    autonumber
    participant DP as Database provider
    participant RC as Reconciler
    participant ST as Store
    participant RX as REFERENCE rows
    participant WP as Workloads provider and driver
    DP-->>RC: orders-db result, outputs connectionSecret version 7
    RC->>ST: write status, outputsHash changed
    ST-->>RC: change feed, outputs of orders-db changed
    RC->>RX: rows where toUid is orders-db
    RX-->>RC: orders-api, billing-worker, reports-job
    RC->>RC: re-check bind for billing-worker and reports-job
    RC->>WP: reconcile orders-api with version 7 resolved
    WP-->>RC: workload hash changed, rolling restart
    RC->>WP: reconcile billing-worker, bind still granted
    RC-->>ST: reports-job bind revoked last week, DependenciesReady False, reason BindRevoked
    RC->>ST: each consumer's operation records the cause, orders-db rotate-credentials op-88
```

- **Only real changes fan out.** The RM compares `outputsHash`, so a reconcile that changes nothing re-queues no one.
- **The same rows serve four other jobs:** deleting a referenced resource returns 409 `ResourceInUse`; `bind` is
  re-checked on every change instead of once at PUT (§10.6); faults climb to parents (§5.4); `what-if` lists what a
  change will restart. **[proposed]** Undoing an override is such a change. When it changes an output, `what-if` and
  the deploy name the other applications that read the output and count their resources that restart, by application
  name and count only (§6.1). **[proposed]** A held reader is not reconciled until its hold ends (§10.5).
- **Secret values never enter the store.** The output carries a secret reference and its version, and the driver
  mounts the value. The version is what changes the consumer's workload hash.
- **A parameter or a secret of the environment is a reference too** **[proposed]**. Spec and the last deployed
  document store it unresolved, with rows in this index. When the environment's value changes, its readers are
  reconciled at once, as the three consumers above are, and their spec is not touched, so no override comes of
  it. Each reader's operation records the environment change as its cause.
- **A fifth job for the same rows: the order in which the RM brings resources up** (decision 47, new with the second
  revision of 2026-11-22). **Decided by you, 2026-11-23** (decision card, "References set the order"; §1), in the
  card's words: "In one application the RM creates or updates a resource once what it reads is Ready. Across
  applications your pipeline orders them." Until that revision this document promised a wait in one place only:
  inside a composite, a workload that depends on a tier waits until that tier is Ready (§8.8). Between two resources
  that a document declares, nothing was said. A hub that reads a database the application declares needs it said
  (§8, decision 46), and so does `orders-api`, which reads `orders-db`. So within one application, the RM creates or
  updates a resource only once every resource it reads is Ready. Across two applications nothing waits, and the
  pipeline orders the two deploys. What the sub-bullets say beyond the card's two sentences and its cost is mine and
  **[proposed]**, and each says where that begins. The first such thing is here: until what it reads is Ready the
  dependent reports `DependenciesReady=False`, within one application and across two, and the card named no
  condition.
  - **How.** No AppHost writes a wait for what a resource reads. You chose that with the card's label, and you did
    not choose the option under which the developer writes each wait. Whether an AppHost may one day write a wait
    where nothing is read is not designed and not decided (§15). The mechanism is mine: the reference rows tell the
    reconciler what a resource reads and whom to look at again when `Ready` changes. So a change of `Ready` fans out
    to the readers, as a change of outputs does.
  - **At a first deploy and afterwards.** The card's "creates or updates" covers both. At a first deploy the RM does
    not create the dependent before the resource it reads is Ready, so the dependent's program does not start before
    then. By my reading "creates" is the first roll-out on the platform: the resource is stored at admission with
    the rest of its document, and it reports the condition while it waits. At a later deploy the dependent keeps
    running what it ran, and takes its own change once the resources it reads are Ready again. That it keeps running
    what it ran is my consequence and **[proposed]**. The agent still never gates a program's start (§5.5): the
    order is in what the RM creates, and when.
  - **One condition, told apart by its reason** **[proposed]**. `DependenciesReady=False` is the condition that a
    revoked bind sets in the diagram above, with the reason `BindRevoked`. Here the reason names the resource that
    is not Ready. This document does not fix that reason's name.
  - **What does not wait.** A reference to another application's resource delays nothing: the card said "Across
    applications your pipeline orders them." Around that sentence the design is mine. Admission already requires
    that resource to exist (§11.4), and whether it is Ready is reported and not waited for. Mine as well: a
    parameter or a secret of the environment is a reference and not a resource, so it delays nothing. You agreed to
    that on 2026-11-24 (open-points document, "agree with your leaning"; §1).
  - **A cycle.** Resources of one application that read each other in a circle would wait for each other for ever.
    An AppHost cannot write one, because a declaration can use only what is declared above it. A document written by
    hand can, and admission refuses it. Since your answer of 2026-11-24 a reference that only names the resource it
    acts on orders too (below), so by my reading a circle that closes through one is refused as well. The card did
    not speak of a cycle. On 2026-11-24 you agreed that admission refuses one (open-points document, "agree with
    your leaning"; §1). That a circle which closes through a reference that only names is refused too stays my
    reading.
  - **The price.** You accepted it with the answer, in the card's sentence: "Cost: while a resource is not Ready, no
    change reaches its readers." What follows is my account of that cost and not your words. A deploy takes as long
    as its longest chain of reads. One resource that does not become Ready holds back every resource of its
    application that reads it. By the card's words that includes a reader that would have run well enough without
    it, and whether such a read gets an exemption is open (§15). It also holds for a change to the reader itself:
    while `orders-db` is not Ready, a new image of `orders-api` is not rolled out. And the RM does not order two
    applications. Mine and **[proposed]** around that: a pipeline that deploys a reader before the application it
    reads from has ever been deployed is refused at admission, because the other resource does not exist (§11.4).
    Once that resource exists, a reader that is deployed while it is not Ready reports the condition and is not held
    back. How long a step of a deploy's operation waits for a resource that is not Ready, and how that step ends, is
    not designed here (§15, open questions). The card's reason said so: "Not designed: how long a wait lasts, how it
    ends, and a wait where nothing is read." On 2026-11-24 you gave the direction for the first of the three: "I
    think the wait should depend on the resource itself. This metadata should be provided to the ResourceManager
    from the provider itself at registration." (§1). By my reading the wait is then the resource type's. v2 compiles
    providers into the RM and has no registration at run time (§7.1), so by my reading "at registration" is what a
    provider declares in the attributes that the catalog generator reads. Both readings are mine and **[proposed]**.
    What that metadata holds, and what a step does when the wait runs out, is not designed.
  - **Which references order.** Decided for a resource that reads another: the card said "what it reads", and its
    question named "a program and the database it reads". By my reading a resource reads another where it takes a
    value from one of its outputs for its own program or settings, as `orders-api` takes the connection secret of
    `orders-db` and a hub takes that of the database it names. The card did not decide it for a reference that only
    names the resource it acts on, and you answered that on 2026-11-24 (the end of this passage): an exposure's
    `Target`, an egress rule's `From`, and the `AppliesTo` of a network policy and of a disruption budget. Such a
    reference hands nothing to a program. But §10.5 has the driver take the target's selector from the target's
    `status.outputs.platform`, so by the plain test of taking an output it would count as a read. Until the card
    this rule said "every resource it references". Read by those words it created `orders-api-ingress` only after
    `orders-api` was Ready, so that the program was up before the policy that limits its ingress existed. I wrote
    the card's sentence in narrower words so that your answer would not decide that case. By my reading the card's
    sentence says nothing of the policy and the program. Read with §10.5 it could also be held to order the policy
    after the program. Neither reading was yours. On 2026-11-24 I asked whether a declaration that only names a
    program waits for that program, and you answered: "Yes it should wait" (§1). So an exposure, an egress rule, a
    network policy and a disruption budget come after the program they name, as this rule had it before the card.
    `orders-api` is then up for a moment before `orders-api-ingress` exists, which fits your direction of the same
    day that for now every resource allows all (§8.7). A read that a program can run without is another matter: by
    the card's words it orders as any other read does. `messages` and `config` read `logs.Url` for telemetry, so
    they wait for `logs`. An exemption for such a read is not designed. §15 still asks about that exemption. One
    caution about the word: elsewhere this document, the surface's reference and the `reads` line that a run prints
    use "reads" for any use of another resource. In this rule the word has the narrower sense given here, and that
    sense is mine.
  - **What else the rule could have been.** Two other rules were the plain alternatives. They were the card's two
    other options, you chose neither, and this document designs neither. Under both, the wait inside a composite
    would have stayed as it is (§8.8). In the first, a reference orders nothing and the AppHost names what each
    resource waits for. **[Certain]** for the next sentence: an Aspire AppHost is written that way, where
    `WithReference` hands a resource its connection and orders nothing, and `WaitFor` holds its start until the
    other resource is running and its health checks pass. What that rule gains is my reading: it can order what no
    reference shows, and it does not hold back a reader that runs well enough without what it reads. Its price: the
    sections surface would need a member for it, and a wait that nobody wrote starts a program before its database.
    In the second, the RM orders nothing between declared resources, as Kubernetes orders nothing between two
    Deployments. What that rule gains is my reading too: no resource holds back another, and the reconciler needs no
    ordering (§13). Its price: a program can start before its database is there. One that stays up must try again by
    itself. One that keeps exiting is `WorkloadCrashing` in the table of §5.4, which fails the deploy's operation at
    once, also where Kubernetes would have started the program again a minute later. **[Certain]** for the next two
    sentences: Bicep takes its order from references in the same way. A resource that references another resource of
    the same file is deployed after it, and resources that do not depend on each other are deployed in parallel. The
    two rules differ in what they wait for, and that is my reading: the source says that the other resource is
    deployed first and says nothing of its health, and the rule you chose waits for `Ready`, at a first deploy and
    at every later one. Bicep also has `dependsOn`, for an order that no reference shows. This design has no such
    thing: a resource that must come up after another, and reads nothing from it, cannot say so. Your answer of
    2026-11-23 did not decide whether it should. On 2026-11-24 you first wrote in the open-points document "Yes, we
    should probably include a `DependsOn(..)` API just to be safe." I answered that I would leave it out until a
    real case shows up, and you wrote: "Agreed with your recommendation on `DependsOn`" (§1). So the first version
    has none. The plan member `DependsOn(database, output: …)` of §8.8 is not one, because it reads an output.

### 6.3 Risk 8: what goes wrong under NativeAOT, and why code-first avoids it

The RM is a NativeAOT program with `JsonSerializerIsReflectionEnabledByDefault=false`, like every Cohesion
runtime. Three habits from ARM-style systems break there.

**1. Reflection-based JSON.** It works on JIT and fails in the published RM:

```csharp
// Compiles. Publish warns IL2026/IL3050. At run time it throws:
// System.InvalidOperationException: Reflection-based serialization has been disabled for this application.
WorkloadSpec spec = JsonSerializer.Deserialize<WorkloadSpec>(json)!;

// v2: every contract package ships a source-generated context, and unknown members are an error.
[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(WorkloadSpec))]
internal sealed partial class WorkloadsJsonContext : JsonSerializerContext;

WorkloadSpec spec = JsonSerializer.Deserialize(json, WorkloadsJsonContext.Default.WorkloadSpec)!;
```

**2. A silent typo, which already happens today.** `KubernetesWorkload.GetReplicas` and `DockerWorkload` skip any
extension name other than `replicas` with `continue`. **[Certain]** So `"replica": 3` deploys one replica and
reports success. With `Disallow`, the same document fails at emit, and again at PUT, with `ExtensionFieldUnknown`.

**3. An expression language and a schema engine.** ARM templates carry strings such as
`"[concat(reference('db').outputs.host, ':', parameters('port'))]"`. That needs a parser and an evaluator. Under
NativeAOT, `Expression.Compile()` falls back to an interpreter **[Likely]**, and most JSON Schema validators build
their checks through reflection or emitted code **[Likely]**. v2 needs neither:

```csharp
// A ref is data, not an expression. The RM resolves it with a tree walk before the provider deserializes.
// { "$ref": "Cohesion.Database/databases/orders-db", "path": "outputs.connectionSecret" }
public readonly record struct FabricValue<T>(T? Literal, FabricRef? Ref);   // source-generated converter

// Validation is plain C# over the typed record. The AppHost runs it at emit; the RM runs it at PUT.
public static FabricDiagnostics Validate(WorkloadSpec spec, FabricValidationContext context) =>
    spec.Replicas < 0 ? context.Error("spec.replicas", "ReplicasNegative", "Replicas cannot be negative.") : context.Ok;
```

- Joining strings, as `concat` does, is the program's job: it receives two settings and builds what it needs.
- A platform block stays a `JsonElement` until the registry maps `(platform, host type, apiVersion)` to a
  `JsonTypeInfo<T>`. `[JsonPolymorphic]` cannot span types that platform packages add later. **[Certain]**

---

## 7. Providers, fabric, and platform extensibility

You asked for a robust extensibility abstraction and accepted large escape hatches. I agree, with two conditions.
- **Keep a small portable core anyway.** The local environment exists only because a few things can be said once
  and run anywhere: what to run, ports, replicas, exposure intent, settings, probes. Everything else belongs to a
  platform. **[Likely]**
- **Every escape hatch is something the RM owns:** a field or a resource with status, operations, an inventory and
  teardown. Never a side channel such as a `kubectl apply` hook, which would bring back the debugging problem the
  RM exists to solve. **[Likely]**

On 2026-11-18 you added two things: a resource's workload is predefined by its type, and resources are physical or
virtual. Neither changes the provider contract below, and neither does the third word you added on 2026-11-24,
fabric resources. Both change what an AppHost author writes. §7.3 and §7.4 are rewritten for that, and §7.10 is new.

### 7.1 Three kinds of provider, one contract

| Kind | Examples | Touches a platform? | Produces | Physical, fabric or virtual (§7.10) |
| --- | --- | --- | --- | --- |
| Fabric area provider | `Cohesion.Workloads`, `Cohesion.Networking`, `Cohesion.Storage` | Yes, through the environment's driver | Platform objects | `Cohesion.Workloads/workloads` is physical: it is the primitive every physical resource's plan ends in. Every other type of these areas (exposures, gateways, egress gateways, egress rules, volumes) is a fabric resource |
| Service provider | `Cohesion.IdentityHub`, `Cohesion.Database`, and since decision 18 one per area | Never | Private fabric children | Physical: its `Plan` produces a workload child that runs the area's program |
| Platform-native provider | `Kubernetes.Networking/networkPolicies`, `Kubernetes.Core/manifests` | Yes; shipped in that platform's driver package | Platform objects | Virtual: the platform's own object, on that platform only |

Physical means Cohesion runs a program for the resource. A fabric resource is portable and runs no program: every
platform's driver does the work its own way. Virtual means a platform's own object. Either of the last two is a full
resource to the RM, and what exists in the environment is an object of the platform. The words are yours, and they
sort the types without changing the contract. §7.10 has the definitions. Until 2026-11-24 this document called a
fabric resource virtual as well. You answered decision 17 on 2026-11-19 and its follow-up on 2026-11-24 (§1), and
this document follows your words since then.

**Decided by you, 2026-11-19 (decision 33).** A provider of any of the three kinds ships types and actions, and never
a web service of its own. The RM serves every resource's API on its one listener (§5.2), and the contract below has
no member for a route or a listener.

```csharp
namespace Assimalign.Cohesion.Fabric;

public interface IResourceProvider
{
    ResourceProviderManifest Manifest { get; }      // generated from assembly attributes (below)

    // Pure, and shared with the AppHost, which runs it at emit.
    FabricDiagnostics Validate(ResourceView view, FabricValidationContext context);

    // Pure: the children, tiers and start order for this spec in this environment. What-if shows it before anything exists.
    FabricPlan Plan(ResourceView view, FabricEnvironment environment);

    // Level-triggered and idempotent. Observes, acts, and reports. Never writes the store.
    ValueTask<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken ct);
    ValueTask<ReleaseResult> ReleaseAsync(ReconcileContext context, CancellationToken ct);
    ValueTask<ActionResult> InvokeActionAsync(ActionContext context, CancellationToken ct);
}

public sealed record ReconcileResult(
    ProvisioningState State,
    IReadOnlyList<FabricCondition> Conditions,
    IReadOnlyDictionary<string, JsonElement> Outputs,
    IReadOnlyList<ChildResource> Children,          // private, owned, named "<self>.<suffix>"
    IReadOnlyList<FabricFault> Faults,              // every cause, not one
    TimeSpan? RequeueAfter);
```

```csharp
// The catalog is closed per RM build: the generator scans these attributes (the ComponentIntegrationGenerator pattern).
// The store tier is the hub's private database. A hub whose declaration names a database has the web tier only
// (§8, decision 46) [proposed].
[assembly: ResourceType("Cohesion.IdentityHub/identityHubs", ApiVersions = ["2026-12-01"], Tiers = ["web", "store"])]
[assembly: ResourceAction("Cohesion.IdentityHub/identityHubs", "restart", Operate = true)]
[assembly: ResourceAction("Cohesion.IdentityHub/identityHubs", "rotate-signing-key", Sensitive = true)]
// The next three act on the hub's private database. On a hub that names a database each is refused with
// StoreNotOwned [proposed]: backup, restore and schema approval are then the Database resource's.
[assembly: ResourceAction("Cohesion.IdentityHub/identityHubs", "approve-schema-change", Sensitive = true)]
[assembly: ResourceAction("Cohesion.IdentityHub/identityHubs", "restore", Sensitive = true)]
[assembly: ResourceAction("Cohesion.IdentityHub/identityHubs", "rollback-store", Sensitive = true)]
// The provider writes its roles out. Its Operator: read, the actions marked Operate, and settings/write.
[assembly: BuiltInRole("Cohesion.IdentityHub Operator",
    Actions = ["Cohesion.IdentityHub/identityHubs/read", "Cohesion.IdentityHub/identityHubs/actions/restart",
               "Cohesion.IdentityHub/identityHubs/settings/write"])]
// Its Administrator: the Sensitive actions, each by name, because no wildcard matches one.
[assembly: BuiltInRole("Cohesion.IdentityHub Administrator",
    Actions = ["Cohesion.IdentityHub/identityHubs/actions/rotate-signing-key",
               "Cohesion.IdentityHub/identityHubs/actions/approve-schema-change",
               "Cohesion.IdentityHub/identityHubs/actions/restore",
               "Cohesion.IdentityHub/identityHubs/actions/rollback-store"])]

// Two other providers: an action that says which spec path it writes, an operable setting, and a part.
[assembly: ResourceAction("Cohesion.Web/applications", "scale", Operate = true, PatchesSpec = ["spec.replicas.min"])]
[assembly: OperableSetting("Cohesion.Web/applications", "Cors:*")]
[assembly: ResourcePart("Cohesion.Database/databases", "storage", Paths = ["spec.storage"])]
```

The attributes and members that the block gained on 2026-11-21 are `Operate`, `PatchesSpec`, `OperableSetting` and
`ResourcePart`, with the role `Cohesion.IdentityHub Administrator`. The names are mine and **[proposed]**. What they
do is decided (by you, 2026-11-21, decisions 41 and 42, §10.6). `BuiltInRole` keeps its name: it declares what this
document now calls a predefined role. The `restart` action of the hub and the path `spec.replicas.min` are examples
of mine, there to show the two marks.

**[proposed]** The second revision of 2026-11-22 added two comments to the block and no line of code. `Tiers` still
lists `store`: it is the tier of a hub's private database, and a hub whose declaration names a database has the web
tier only (§8, decision 46). `approve-schema-change`, `restore` and `rollback-store` act on the private database. On
a hub that names a database each is refused with `StoreNotOwned`, in a message that names the database, because the
hub does not own that store. The hub's Administrator role keeps its four actions as you decided them. Nothing is
added here for `Cohesion.Database/databases`: what a Database role may do about restore and schema approval is an
open question of §15.

- **Only the owner's reconcile writes a child.** A client write to one returns 409 `OwnedByComposite` to a caller who
  may see the child. A caller without `Cohesion.Resources/private/read` gets 404, exactly as for a path that does not
  exist, because a 409 would tell that caller that a private child is there (§10.5, decision 35). The one client that
  may write a child is the holder of a hold on its composite, and only while it is the holder, still holds `pause` on
  the composite and holds `private/read` there (§10.5). A holder without `private/read` only stops the reconcile.
- **A service provider never contains Docker or Kubernetes code.** If it did, that code would be copied into every
  area. **[Likely]** That was v1's main structural decision, and it stands.
- **Sensitive actions** never match a wildcard in a role. They must be named (§10.6). A provider's Administrator role
  names the provider's own, as the block above does for the hub. Incident Responder names `pause` and `resume`, which
  the RM defines on every type. A custom role may name a Sensitive action too, and assigning such a role then takes a
  sender who holds that action or an Owner's `escalate` (§10.6). Six names are guarded in the same way and more
  strictly: no wildcard matches them, and no custom role holds them at all (§10.6).
- **A provider says what on-call may do on its types** (decision 41). It has three marks, and each is closed until the
  provider writes it. `Operate = true` puts an action into Operator and into the provider's own Operator, so one mark
  feeds two roles. The mark does nothing on a Sensitive action. `OperableSetting` lists the settings that the
  provider's own features register and that a holder of `{type}/settings/write` may change, and the provider also
  names the sections its host reads, such as `Authentication`, in which no AppHost may list a key. `ResourcePart`
  assigns spec fields to a named part, and each part is a permission, `{type}/{part}/write`. The names `settings`,
  `actions`, `read`, `write`, `delete`, `bind` and `move` are refused as part names. A field in no part takes
  `{type}/write`. What it costs: providers do the first work, and none has. Until a provider has written its marks,
  Operator and the provider's own Operator gain nothing on its types. What else the generator refuses is fine print
  and **[proposed]** (§10.6, decision 45).
- **A provider writes its roles out** (decision 42). `{Namespace} Reader`, `{Namespace} Contributor` and
  `{Namespace} Operator` list their permissions by name, as the block above does, and `{Namespace} Administrator`
  lists the Sensitive actions. `Cohesion.IdentityHub Operator` held `actions/*` before, and no wildcard matches a
  Sensitive action, so nobody held `rotate-signing-key`. It now holds the actions marked `Operate`, and the
  Administrator holds the four Sensitive ones. `restore` and `rollback-store` are Sensitive since 2026-11-21: before,
  the text only tied them to a hold (§8.11).
- **A provider never writes the spec of a resource that a document declares** (§6.1; decision 35, decided by you on
  2026-11-21). A deploy, a PATCH and an action marked as patching spec write it, and nothing else does.
  `ReconcileResult` has no member for spec: what a provider decides once and must remember is status, as the store
  tier's placement is (§8.2). A private child is different. Its spec is the output of its owner's plan, computed again
  from the owner's spec, and the reconciler writes it. Nobody can PATCH a private child, because of the composite's
  system deny (§10.5), the holder of a hold on its composite excepted, on the three conditions of the first bullet.
  What the holder writes is not an override: the reconcile after the hold plans the child again. So a child never
  carries an override.
- **The catalog says where an action's lasting effect lives** (§6.1, decision 35): on the platform, in a record the
  RM owns (status, or `metadata.hold` for `pause` and `resume`), or in spec. An action that patches spec
  is marked as such, what it leaves is an override, and the next deploy undoes it. The mark is `PatchesSpec`, a list
  of the paths the action may write (decision 41). The RM refuses a PATCH that it sends for the action at any other
  path, so the action's caller needs `{type}/actions/{name}` and no `{type}/write`.

### 7.2 Platforms are compile-time references

```csharp
namespace Assimalign.Cohesion.Fabric;

public abstract class FabricPlatform                     // one per deployment target; never loaded as a plug-in
{
    public abstract PlatformName Name { get; }                       // "kubernetes"
    public abstract ApiVersion ContractVersion { get; }              // the extension and type set this build serves
    public abstract void Configure(IFabricPlatformBuilder platform);
}

public interface IFabricPlatformBuilder
{
    IFabricPlatformBuilder AddExtension<THub>(FabricExtension<THub> extension) where THub : class;   // T1
    IFabricPlatformBuilder AddResourceType(IResourceProvider provider);                               // T2, T3 (platform namespace only)
    IFabricPlatformBuilder AddFaultClassifier(IFabricFaultClassifier classifier);
    IFabricPlatformBuilder AddSystemDriver(IFabricSystemDriver driver);                               // §9
}

namespace Assimalign.Cohesion.Workloads;

public interface IWorkloadDriver<TExtension> where TExtension : class
{
    WorkloadCapabilities Capabilities { get; }
    FabricDiagnostics Validate(WorkloadView<TExtension> view);                                   // pure
    ValueTask<FabricDiagnostics> PreflightAsync(WorkloadView<TExtension> view, CancellationToken ct);  // live checks, server dry-run
    ValueTask<WorkloadObservation> ReconcileAsync(WorkloadView<TExtension> view, FabricOperation operation, CancellationToken ct);
    ValueTask<FabricRelease> ReleaseAsync(WorkloadView<TExtension> view, CancellationToken ct);
}

public sealed record WorkloadCapabilities(
    Support ProgramSource, Support ImageSource, int MaxReplicas,
    Support PersistentMounts, Support Stateful, Support OneShotTasks, Support Probes,
    Isolation Isolation);                                   // None | Process | Container

public readonly record struct Support(SupportLevel Level, string? Note = null);   // Native | Emulated | Unsupported
```

- The RM program registers its one platform with `builder.Services.AddKubernetesPlatform(...)`, a component
  integration that registers a `FabricPlatform` singleton. `ResourceManager.Hosting` never references a platform.
  **[Likely]**
- The GK5/GD5 revision and workload-hash logic and `TemplateVersion` stay inside each driver's `ReconcileAsync`.
  **[Certain, today's rule 3]**
- **Capabilities make degradation loud.** Every portable field resolves to Native, Emulated or Unsupported.
  Emulated is allowed only where the environment's policy permits it, and shows as `Emulated=True`. Unsupported is
  always a validation error. A value limit is a capability too: `MaxReplicas: 1` on inprocess. Since decision 20 that
  one limit is not refused: the in-process platform applies it as its own rule, runs one instance and prints the
  reason (§7.10).

### 7.3 The escape hatch: four tiers in the document, one block in the AppHost

The four tiers are unchanged in the document. They say where a platform-specific thing sits in a resource, and the
rules below still bind every driver and every admission. What changed on 2026-11-18 is who writes them. Before, an
AppHost author wrote every tier by hand on every workload. Now a physical type's provider writes the workload, and
the author reaches a tier only where the type's answer is wrong.

| Tier | What it is in the document | Where it sits | How an AppHost reaches it now |
| --- | --- | --- | --- |
| **T0 portable field** | Intent that every driver implements, emulates or rejects | `spec.*` of a portable type | The type predefines it. A declaration surfaces what an author may set (`Scale`, `Settings`, `Storage`, `Size`). The hatch's first reach adds a port the type does not predefine |
| **T1 typed platform extension** | Typed settings for one platform, attached to a portable resource | `spec.platforms.<platform>`, with its own `apiVersion` | On a physical resource: a platform block inside `WorkloadHatch`, the second reach. On a fabric resource: `Kubernetes = new() { ... }` directly on the declaration, because there is no workload to hatch into |
| **T2 platform-native type** | A first-class resource type that exists only on its platform | Its own resource, such as `Kubernetes.Networking/networkPolicies@2026-12-01` | A verb on the platform's section: `app.Kubernetes.AddNetworkPolicy`, `app.Kubernetes.AddPodDisruptionBudget`, `app.Docker.AddNetwork`. Virtual, one platform |
| **T3 raw** | (a) arbitrary platform objects; (b) patches on objects the driver generates | (a) a `Kubernetes.Core/manifests` resource; (b) `spec.platforms.<platform>.patches[]` | (a) `app.Kubernetes.AddManifest`. (b) `AddToPodTemplate` in the hatch's Kubernetes block, the third reach |

The **overlay** (a merge over portable fields, keyed by platform) is removed from the surface. v2 had one use for
it, one replica in process, and that is now a rule of the in-process platform (decision 20, §7.10).

So an AppHost has **one hatch**: `WorkloadHatch`, a block on a physical resource, with one narrower block per tier
on a composite (decision 21). §7.10 says what its three reaches are, what it cannot change and how an author finds
out. The low-level workload has no hatch: it predefines nothing, so there is nothing to escape from, and its platform
block sits directly on its declaration.

Rules that hold across the tiers:
- **A driver sees only its own platform's blocks** (today's G25). An exclusion is reported, never silent.
- **Unknown fields are fatal** at every tier (§6.3).
- **Precedence is the environment, then the type, then the hatch,** field by field. The hatch adds to the block the
  type predefines and never replaces it, and it cannot take away what the type needs.
- **Promotion.** A T1 field moves into T0 once two drivers implement it natively. Never the other way. **[Likely]**
- **The read side is an escape hatch too.** A portable resource reports `status.outputs.platform.<platform>`. T2 and
  T3 pieces target Cohesion-generated objects through `$ref`, never through a hard-coded name. In an AppHost that is
  a typed reference to the resource: `AppliesTo = ordersApi`.
- **T1 may not silently contradict T0.** A T1 field that takes over a T0 meaning must say so in T0. Autoscaling
  writes `replicas: { "managedBy": "platform", "min": 2, "max": 10 }`, and `what-if` prints the effective value
  per environment. In an AppHost the range is the portable `Scale = Scale.Between(3, 10)`, and the hatch's
  `AutoscaleCpuPercent` only says how Kubernetes picks a count inside it. Without a range it is refused on its line.
  The range is spec, and the document writes it. The count the platform picks inside the range is status, so it is
  never an override and no deploy resets it (§6.1; decisions 35 and 38, decided by you on 2026-11-21).
- **T3b patches may only add.** Every path the driver renders from a T0 field or an invariant belongs to the
  driver, derived mechanically from what it renders, not from a hand-written list. Whole prefixes are reserved:
  `cohesion.assimalign.com/*`, `app.kubernetes.io/managed-by`, `COHESION_*`. A patch touching one fails with
  `PatchTouchesOwnedField`. Two refusals are new. A patch to a path that has a typed field is refused with the
  field's name, because every blind reader reached for the raw patch before the typed field. A patch that would give
  a pod more privilege than its type has fails with `PatchTouchesPrivilege` **[proposed]**.
- **Composites forward blocks by role, with limits.** A service provider declares its roles (`web`, `store`) and,
  per role, an allow-list of T1 fields: placement, resources, tolerations, node selection. Each role block carries
  its own `apiVersion`, typed as `(platform, child host type, version)`. Patches on a private child are refused
  unless the provider opts in, so nobody can patch IdentityHub's single-writer store into a `RollingUpdate`. In an
  AppHost this is the tier's own hatch, `Store = new() { WorkloadHatch = new() { ... } }`, whose Kubernetes block
  has no host network and no patches. **[proposed]** A hub whose declaration names a database has no store tier, so
  it has no store hatch: `WorkloadHatch` beside `Database` in the `Store` block is refused on its line. What a team
  wants to change about that database's workload goes into the hatch of the database's own declaration (§8.5,
  decision 46).

### 7.4 One document, one view per environment

Two excerpts from the compiled BookStore AppHosts, both abridged. From orders, the lines that declare `ordersDb`, the
parameters and the references to other applications are left out, and so are five settings, the `OperableSettings`
line, the egress rule, the role definition and the role assignment. From networking, the manifest's `Values` map is
left out. The first is the orders application:

```csharp
var app = CohesionApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.Kubernetes);   // the target set

var ordersApi = app.Web.Add<Projects.BookStore_Orders_Api>("orders-api", new()  // no platform word: every platform
{
    Scale = Scale.Between(3, 10),                               // T0, surfaced by the type
    Settings = new()
    {
        ["ConnectionStrings:Orders"] = ordersDb.ConnectionSecret,
        ["Payments:Host"] = paymentsHost,                       // a parameter: the environment supplies it
    },
    WorkloadHatch = new()
    {
        Kubernetes = new()                                      // T1: only the Kubernetes driver reads it
        {
            AutoscaleCpuPercent = 70,
            AddToPodTemplate = new() { ["/metadata/annotations/prometheus.io~1scrape"] = "true" },   // T3b
        },
    },
});

app.Networking.AddExposure("orders-public", new()               // a fabric resource: Emulated on inprocess
{
    Target = ordersApi,
    Gateway = publicGateway,
    Host = publicHost,
    Path = "/api/orders",
    StripPrefix = true,
});

app.Kubernetes.AddNetworkPolicy("orders-api-ingress", new()     // T2: starts app.Kubernetes, exists only there
{
    AppliesTo = ordersApi,                                      // resolves to the workload's uid selector
    IngressOnlyFrom = [publicGateway],
});

return await app.RunAsync(args);
```

The second is the networking application, which owns the gateway that `publicGateway` refers to:

```csharp
var publicTls = app.Kubernetes.AddManifest("public-tls", new()  // T3a: a raw object, Kubernetes only
{
    File = "deploy/public-certificate.yaml",                    // YAML becomes JSON at emit; the RM accepts JSON only
    Outputs = new()
    {
        ["secretName"] = new() { From = "cert-manager.io/v1/Certificate/public-tls", Path = "/spec/secretName" },
    },
    ReadyCondition = "Ready",
});

var publicGateway = app.Networking.AddGateway("public", new()
{
    Listeners = new() { ["https"] = new() { Port = 443, Host = publicListenerHostname } },
    AllowBind = ["identity", "users", "orders", "storefront"],
    Kubernetes = new()                                         // T1 on a fabric resource: on the declaration itself
    {
        TlsSecrets = new() { ["https"] = publicTls.Output("secretName") },   // a reference slot: a literal is refused
        StaticAddress = publicAddress,
    },
});
```

What these files no longer say is as important as what they say. No line gives `orders-api` a port, a node pool or a
request: the `Cohesion.Web/applications` type **[proposed]** predefines the port, and the environment places and
sizes it (§4.3, §7.10). No line says "one replica in process" either.

Rules for the projection the RM computes on every PUT, and that `cohesion emit --view <platform>` prints:

1. **Targeting.** Every document lists `targetPlatforms`. An AppHost writes the set as arguments of `CreateBuilder`:
   at least one platform, closed on that line (decision 23). A PUT to an environment whose platform is not listed
   fails with `PlatformNotTargeted`.
2. **Exclusion is explicit.** A `<Platform>.*` resource exists only in that platform's view. So does a portable type
   declared through a platform's section, such as `app.Kubernetes.VpnGateway.Add` for BookStore's `site-vpn`. A
   `platforms.<p>` block reaches only `<p>`'s driver. Exclusions are listed in the application's status and printed
   on every `cohesion run`.
3. **Closure.** In every targeted view, each `$ref` resolves inside that view. A ref into a platform-only piece is
   legal only inside that platform's block. On the sections surface the commonest case does not compile: the output
   of a Kubernetes-only resource has a type no portable member accepts (CS0029). A portable type that was pinned to
   one platform is checked on the line that reads it: "'public': 'k8s-api' exists on kubernetes only, and this
   resource is declared for every platform. Declare 'k8s-api' through app, or this one through app.Kubernetes too."
   Emit and admission repeat the rule on the document, because the RM trusts neither the compiler nor the AppHost.
4. **Overlays are gone from the surface.** No AppHost writes one. The one use v2 had for them is now a rule of the
   in-process platform: a physical resource runs one instance there, and every local run prints the effective count
   and the reason (decision 20, §7.10).
5. **Environment parameters** cover what differs between environments on the same platform (staging and prod on
   Kubernetes). They stay unresolved at emit. **[proposed]** They stay unresolved in the store too (§6.1, decision
   39): spec and the last deployed document keep a parameter as a reference, with a row in the reference index. The
   value is resolved from the environment resource when the resource is reconciled, as a `$ref` is, and no longer
   once at admission. If spec held the resolved value, every parameter would read as an override. A change of the
   environment's value reconciles its readers at once, as an output change does (§6.2), without touching their spec.
   The projection says which values came from the environment. Node pools, storage classes and the gateway class are
   no longer parameters: the environment's classes carry them (§4.3).

| Resource | `local` view (inprocess) | `prod` view (kubernetes) |
| --- | --- | --- |
| `orders-api` | 1 instance by rule of the platform, printed with the reason; Kubernetes block withheld; `isolation: none` | 3 to 10 instances, autoscaled at 70 percent CPU; node pool from the `stateless` class and requests from size `small`, both from the environment; annotation |
| `orders-public` | Emulated as a loopback route; `Emulated=True` | A route on the `public` gateway, Native |
| `orders-api-ingress` | Excluded, listed in status | NetworkPolicy |
| `public-tls` | Excluded | Certificate, Ready when its `Ready` condition is true |
| `public` | A loopback listener with the development certificate, by rule of the platform; Kubernetes block withheld | A gateway of the `edge` class's gateway class, with the certificate's secret and the static address |

### 7.5 Validation, in four stages

| Stage | Runs in | Checks | Fails as |
| --- | --- | --- | --- |
| 1. Emit | The AppHost, on JIT (`cohesion emit` or `run`) | For **each** targeted platform: projection, closure, T0 against static capability manifests, T1 and T2 validators, T3 structure and protected paths | Non-zero exit, diagnostics grouped per view |
| 2. Admission | The RM's front door, on PUT, and on PATCH (decision 38) | Stage 1 for the environment's platform only; supported versions; environment policy; access (§10). Since 2026-11-21 also each line rule for a role definition and for `OperableSettings`, checked again on the document, and then `RoleEscalation`, `RolePermissionUnknown` and `RoleNotFound` (§10.6) | 400 `ValidationFailed`, nothing stored |
| 3. Preflight | The driver, before the first apply of a generation | CRDs installed, the RM's own permissions, StorageClass and IngressClass exist, server-side `dryRun=All` | `PlatformPreflight=False`; operation step Failed |
| 4. Observation | The driver, continuously | Runtime faults | §5.4 |

`cohesion what-if --env prod --as <principal>` runs stages 2 and 3 with no writes, including the access check for
that principal, so a missing grant shows up before the deploy and not during it. It also names each role and
assignment that `--escalate` would admit (§10.6). **[proposed]** `--as` answers which checks the named principal
fails and never lists what that principal holds, and a caller with `environments/whatIf` may use it (the fine print
of §10.6).

**A PATCH passes the same stages** (§6.1; decision 38, decided by you on 2026-11-21). A PATCH is admitted as a PUT of
the resource it would produce. The RM merges the patch into the stored spec and runs stage 2 on the result: the
environment's policy, the provider's `Validate`, access, the bind check for each reference, and the rows of the
reference index. A PATCH that stage 2 refuses stores nothing, and its errors are a deploy's, `ValidationFailed` and
the others. Three errors are a PATCH's own: `FieldNotPatchable`, for a field its type marks as not patchable;
`SecretLiteralRefused`, which is still **[proposed]**, for a literal put where the last deployed document has a
reference to a secret (§6.1); and, since 2026-11-21, 403 `PathNotPermitted`, for a caller without `{type}/write` whose
narrower rights do not cover every changed path. It names each uncovered path and the permission it needs, and it
stores nothing. §10.6 has the order of the checks. Stage 3 then runs before the driver first applies the new
generation, as it does after a PUT, and a failure there is a failed operation on a stored generation, exactly as for a
deploy. So a PATCH is not a way around what the AppHost surface or admission refuses. A UI that sets `hostNetwork`,
adds a patch to the pod template or points a setting at another application's resource gets the answer that a document
with the same content would get.

**What `what-if` prints** **[proposed]** (§6.1, decision 36). A deploy makes each declared resource exactly what the
document says, so `what-if` compares the new document with what is stored now and shows what the deploy would do to
each resource. You decided on 2026-11-22 that nothing lists a change made through the API (§1). So no heading is for
what the deploy would undo: such a reset is a line under `Changes from code` like any other, and nothing marks it. If
a resource is held, the `Held` notice comes first. Then come two headings for what will change, in this order, and
then the other notices that apply:

| Heading | What is under it |
| --- | --- |
| `Changes from code` | What the new document says differently from what is stored now, but for a one-way field that a PATCH moved, which is under `Cannot be undone` only (below). For spec that is each resource's spec as it is, so the reset of a change made through the API is one more line here, with no mark, no author and no time, and a declared resource that someone deleted through the API is listed as a creation. Each line names the resource, the path, what it becomes (the document's value, or "back to its default" when the document leaves the path out) and what applying it costs (`live`, `restart` or `outage`), and any output that changes, with the applications that read it, by name and count only. The value a resource has now is shown only to a caller who may read that resource (§6.1). Since 2026-11-21 the heading also lists each role added, changed or dropped, with the rights gained and lost, the declared assignments that follow, and for each resource the operable keys added and removed. The `what-if` of `access apply` lists the same for the access file (§10.6) |
| `Changes from the environment or the type` | What changes although the code does not ask for it: a value the environment supplies, or something the type predefines |

| Notice | What it says |
| --- | --- |
| `Held` | Who holds the resource, why and until when. The deploy stores the document's spec and reconciles nothing under a held resource. After a `restore` or a `rollback-store`, also what the reconcile will do when the hold ends (§8.11) |
| `Not in code` | The API-made authorization entries at the application's scopes. The deploy leaves them alone |
| `Cannot be undone` | A one-way field that a PATCH moved: this deploy cannot undo that PATCH. It does not mean that the deploy does something that cannot be reversed. The deploy passes and keeps the applied value, which you decided on 2026-11-19 for a volume that a PATCH grew (decision 37); for every other one-way field it is **[proposed]**. Such an override is listed here only, and not as a line under `Changes from code` (§6.1). The notice's name and wording are **[proposed]** |

The deploy's operation lists the same afterwards, in its steps (§5.4, §6.1). Neither the server nor the CLI refuses a
deploy because of an override: no command has a gate for pipelines, which you decided on 2026-11-22 (§11.1).

The sections surface adds two earlier moments in front of stage 1, both inside the AppHost. The compiler refuses a
wrong shape: the surface has 62 negative cases, such as a project of the wrong kind, a Kubernetes-only output in a
portable setting, or a bare `{` after `=`. A wrong value throws on the line that writes it when the AppHost runs,
before anything is emitted, with a sentence that says what to write: 130 of the 143 guard cases, such as `"50GB"`,
`Scale.Between(10, 3)` or a name declared twice (`SURFACE.md` §5). Since 2026-11-24 every verb also takes a
callback, and two things are refused there that the compiler refused until then: a write after `Add`, and a member
that a callback writes twice (§11.4). **[Certain]** Neither replaces a stage. The RM never sees the AppHost's
source, so stages 1 and 2 repeat every rule on the document. Since 2026-11-21 the same two moments catch a mistake
in a role: a misspelled or guarded permission does not compile, and a reserved role name throws on its line (§10.6).
The counts in this paragraph are those of 2026-11-18.

### 7.6 The platform trust boundary

RBAC in the RM is scoped per application (§10). The platform has to enforce the same boundary, or a raw escape
hatch walks around it. The critique found three paths that did exactly that in the draft. **[Certain]** for each
mechanism named:

- **One namespace per application on Kubernetes**, one network per application on Docker. Applications in one
  environment no longer share a namespace, so a Secret volume cannot name another application's Secret.
- **Every T1 or T2 field that names a platform object is a `$ref` slot.** A gateway's `TlsSecrets` takes
  `publicTls.Output("secretName")`, a reference checked with `bind`. A literal secret name does not compile in an
  AppHost (CS0029), and admission refuses one in a document written by hand.
- **Privilege comes from the type and is gated by the environment [proposed].** The host's network and extra
  capabilities reach a pod in two ways only: a type that needs them (`VpnGateway`), or the typed `HostNetwork` and
  `Capabilities` fields of a hatch. Admission refuses both unless `policy.privileged.allow` lists the application
  (§4.3). A patch is not a third way in (§7.3).
- **T3a kinds are allow-listed per environment.** `rbac.authorization.k8s.io/*`, `admissionregistration`,
  `apiextensions` and Secret-reading kinds are denied by default. The driver applies T3 objects while
  impersonating the application's own ServiceAccount, so the cluster's own authorization bounds them as well.
- **One field manager per resource**, `cohesion/<uid>`, instead of today's single `cohesion-gateway` manager with
  `force: true` on every apply (`KubernetesInfrastructure.cs:58, 222-230`). **[Certain]** Before applying a T3
  object the driver reads it, and refuses with `OwnershipConflict` if it carries another uid label or none.
- **Selectors use the uid label.** Today's Deployment selector is the resource name alone
  (`KubernetesWorkload.CreateDeployment`), so two applications' `cache` Deployments would select each other's pods.
  **[Certain]** Selectors are immutable, so this has to be right at create.
- **Teardown deletes only objects carrying the matching uid label.**
- **Cost:** moving a stateful resource between applications is a redeploy, because its namespace changes.
- **A change made on the platform directly is drift, not an override** **[proposed]** (§6.1). An override can only
  come from a write to spec through the RM's API, and the next deploy undoes it. Drift never reaches spec: someone
  edited a Deployment with `kubectl`, behind the RM. No deploy is needed to undo it.
  The driver's next reconcile applies what it renders again or reports `OwnershipConflict` (§5.4), and the rules above
  stay as they are. **[Likely]** for what the driver does.

### 7.7 Versioning

- **A T1 extension is identified by `(platform, host type, apiVersion)`** and versions independently of its host
  type. Contract packages convert each version to one hub type in C#.
- **The workload hash covers what the driver renders,** after patches, or an explicit append-only field list where
  absent equals default. Never the serialized hub model: adding a nullable field to the hub would change every hash
  and restart every pod on an RM upgrade. Today's hash is an explicit list (`KubernetesWorkload.GetWorkload`).
  **[Certain]** Golden-hash tests fail when an upgrade changes the hash of an unchanged fixture.
- **Deprecation.** A deprecated version is accepted with a `Warning` header. A version is removed only after no
  PUT has used it for N days, measured at admission, and the RM refuses to activate a platform build that drops a
  version still stored.
- **Patches survive template changes safely.** After a `TemplateVersion` bump, a patch that no longer applies is a
  `PatchNotApplicable` fault, and the driver **holds the previous template**, because the patch may be the one that
  made it secure.
- **Across repositories.** cohesion-platforms pins one cohesion build, so `FabricPlatform` and
  `IWorkloadDriver<T>` are a cross-repository API. Keep them small. The RM refuses a platform built against an
  incompatible contract major version.

### 7.8 Packages

One package set per platform, not one per fabric area per platform. Platforms cannot be mixed, so a platform's
Workloads, Networking and Storage drivers always ship together and share one client. **[Likely]**

```mermaid
flowchart TB
    subgraph user["User and operator projects"]
        AppHost["Acme.AppHost<br/>sections and declarations"]
        RMProg["RM program, stock image or custom<br/>Sdk.ResourceManager"]
    end
    subgraph lib["cohesion: libraries/"]
        Agent["App kernel agent<br/>reports, pulls actions"]
    end
    subgraph res["cohesion: resources/"]
        RMH["ResourceManager.Hosting<br/>routes, store, reconciler"]
        IHP["Area.ResourceProvider, one per area<br/>type, section, what it predefines,<br/>validators, Plan"]
    end
    subgraph fab["cohesion: fabric/"]
        FRoot["Fabric root<br/>envelope, ref, contracts, faults, authoring"]
        WL["Workloads"]
        NW["Networking"]
        SG["Storage"]
        FIP["Fabric.InProcess<br/>contract and drivers"]
    end
    subgraph plat["cohesion-platforms: platforms/Kubernetes/"]
        KC["Fabric.Kubernetes<br/>app.Kubernetes, blocks, T2 specs, validators"]
        KD["Fabric.Kubernetes.Drivers<br/>drivers, T2 and T3 providers,<br/>classifier, system driver"]
        KCL["Thin AOT REST client"]
    end
    WL --> FRoot
    NW --> FRoot
    SG --> FRoot
    FIP --> WL
    FIP --> NW
    FIP --> SG
    RMH --> FRoot
    IHP --> FRoot
    KC --> WL
    KC --> NW
    KC --> SG
    KD --> KC
    KD --> KCL
    AppHost --> KC
    AppHost --> FIP
    AppHost --> IHP
    IHP --> WL
    IHP --> SG
    RMProg --> RMH
    RMProg --> KD
    RMProg --> IHP
    KC -.->|"F5: no client in a contract"| KCL
    WL -.->|"F4: areas meet through ref only"| NW
```

| Package | Repository | References |
| --- | --- | --- |
| `Assimalign.Cohesion.Fabric` | cohesion `fabric/` | `libraries/` only |
| `Assimalign.Cohesion.Workloads`, `.Networking`, `.Storage` | cohesion `fabric/` | Fabric root |
| `Assimalign.Cohesion.Fabric.InProcess` | cohesion `fabric/InProcess/` | The three areas. Same mechanism as the other platforms, which keeps the contract honest. The builder surface had a class named `InProcess` that collided with this name. The sections surface has none: an AppHost writes `Platforms.InProcess`, `app.InProcess` and `InProcess = new() { ... }`, which are all members |
| `Assimalign.Cohesion.Fabric.<Platform>` | cohesion-platforms | The three areas. **No platform client**: the AppHost and the local RM need it for the platform's section, its blocks and validation |
| `Assimalign.Cohesion.Fabric.<Platform>.Drivers` | cohesion-platforms | The contract package plus the platform client |
| `Assimalign.Cohesion.<Area>.ResourceProvider` | cohesion `resources/<Area>/` | The fabric root and Workloads, plus Storage for a stateful type. One per area (decision 18). Carried by the AppHost and by the RM |

Package names are **[Guessing]**. There is no platform agent package any more: the agent is platform-neutral and
lives in the App kernel (§5.5).

**A predefined workload needs a provider package per area (decision 18).** v2 planned two, for IdentityHub and
Database, and default 15 said composites start with IdentityHub. BookStore alone needs six more that do not exist:

| Provider package | Resource type **[proposed]** | BookStore resources |
| --- | --- | --- |
| `Assimalign.Cohesion.Web.ResourceProvider` | `Cohesion.Web/applications` | `users-api`, `orders-api`, `storefront` |
| `Assimalign.Cohesion.LogSpace.ResourceProvider` | `Cohesion.LogSpace/logSpaces` | `logs` |
| `Assimalign.Cohesion.ConfigurationStore.ResourceProvider` | `Cohesion.ConfigurationStore/configurationStores` | `config` |
| `Assimalign.Cohesion.MessageHub.ResourceProvider` | `Cohesion.MessageHub/messageHubs` | `messages` |
| `Assimalign.Cohesion.Rezolvr.ResourceProvider` | `Cohesion.Rezolvr/resolvers` | `public-dns` |
| `Assimalign.Cohesion.VpnGateway.ResourceProvider` | `Cohesion.VpnGateway/vpnGateways` | `site-vpn` |

In the end it is one per area, and the repository has eighteen. **[Certain]** for the six: each exists today only as
one stub file. Whether Rezolvr and VpnGateway are among the eighteen was not checked (§12.4); if they are not, the
count is higher. What it costs beyond the count:

- **The RM must be built with every provider its environment uses.** The stock image of decision 6 therefore
  carries all of them (§9.10).
- **A provider's author writes more on this surface than on any shape the panel compiled** (`SURFACE.md` §12): a
  resource class, a declaration class, what the type predefines, a section on `app` and on another application, a
  `Roles` extension, and the spec, `Validate` and `Plan` behind them. Decisions 41 and 42 add to that list
  (2026-11-21): the type's operable settings and reserved sections, its parts, `Operate` and `PatchesSpec` on its
  actions, and its roles written out (§7.1). `Permissions.<Area>` is generated from those attributes.
- **Each `Sdk.<Area>` must state its resource type,** so that the generated `Projects` class can type
  `Projects.BookStore_Orders_Api` by kind. A Database project as the type argument of `app.Web.Add` is then a
  compile error (CS0311).

**One namespace for the AppHost surface (decision 24).** Every first-party type an AppHost names is in
`Assimalign.Cohesion.Fabric.Providers`, and every package adds its section there, so an AppHost has one `using`
line. You named that namespace on 2026-11-24 as the root namespace of the provider packages (§1). Until then this
document proposed `Assimalign.Cohesion.AppHost`. That the application builder, the fabric areas and the platform
packages declare their AppHost types there too is **[proposed]**. Two costs:

- **The rule is not written.** You wrote of it: "Probably should make this a rule as well." A provider package pins
  that namespace as its `RootNamespace`, whatever its assembly is called, and all of its code declares it. That
  needs no exception to COHNS001, which fails only a project that pins no root namespace, and one more case in the
  sentence of `general-rules.md` that says what the pin normally is. **[Certain]** for the rule's text on main. A
  package that is not a provider package and still declares AppHost types there, the application builder's or a
  platform's, either pins the same namespace or needs an exception for those files. The stubs do not exercise the
  rule; §12.4 has the row.
- **Sections share one flat space.** Two vendors that both add `app.Cache` collide where the section is used
  (CS9339), and no `using` can separate them because there is only one. That needs a naming rule and an analyzer
  (decision 31).

### 7.9 AOT for the drivers

The drivers now run inside the NativeAOT RM. The cohesion-platforms waiver (2026-07-20) assumed separate
deploy-time gateways. **[Certain]** Today's drivers use `KubernetesClient` 17.0.14, which is not trim-safe
**[Likely]**; a reduced `KubernetesClient.Aot` exists. Options:
- **(a)** `KubernetesClient.Aot`, if it covers server-side apply, Events, TokenReview and Leases.
- **(b) Recommended:** a thin REST client with source-generated JSON. The driver needs roughly a dozen endpoints
  plus raw-JSON server-side apply, and Docker already uses the BCL `HttpClient` over a socket. **[Certain for Docker]**
- **(c)** Publish the RM on JIT as a written exception under `deviations.md`.

### 7.10 Physical, fabric and virtual resources, and predefined workloads (added 2026-11-18)

You asked for two things on 2026-11-18 (§1): that a resource's workload be predefined, with an escape hatch for the
developer who wants more control, and that resources be called **physical** or **virtual**. On 2026-11-19 and
2026-11-24 you said what the second word covers and added a third, **fabric** resources. This section says what
those words mean in v2, what each changes, and what each costs. §11.4 is the AppHost surface built on it.

The uncomfortable part first. **None of this runs.** The surface compiles against stubs that record declarations.
Six provider packages that BookStore needs do not exist, a size and a class are labels that nothing resolves, and the
one-instance rule below is a printed phrase (`SURFACE.md` §7). **[Certain]**

#### The three words

- **Physical.** Cohesion runs a program for the resource: an area's runtime built with `Sdk.<Area>` (a database, an
  IdentityHub, a web application), or the author's own project or image through the low-level `Workload` type. A
  declaration that names a project runs a program, so it is physical.
- **Fabric.** A portable type that runs no program of Cohesion's: an exposure, a gateway, an egress gateway, an
  egress rule, a volume. The resource has an id, a lifecycle, access and outputs in the ResourceManager like any
  other, and every platform's driver does the work its own way. The name is yours, since 2026-11-24.
- **Virtual.** A platform's own object, declared through that platform's section and shipped with the platform's
  provider: a Kubernetes NetworkPolicy, a disruption budget, a raw manifest. It has an id, a lifecycle, access and
  outputs in the ResourceManager too, and it exists on that platform only. That is your answer of 2026-11-19.

They map onto §7.1's three kinds of provider without changing the contract. **[Likely]**

| §7.1 | Your word | Why |
| --- | --- | --- |
| Service provider (`Cohesion.Database`, `Cohesion.IdentityHub`, `Cohesion.Web`) | physical | `Plan` produces a workload child that runs the area's program |
| Fabric area provider, `Cohesion.Workloads/workloads` | physical | The primitive every physical resource's plan ends in |
| Fabric area provider, every other type (`exposures`, `gateways`, `egressGateways`, `egressRules`, `volumes`) | fabric | The driver produces platform objects and nothing else |
| Platform-native provider (`Kubernetes.Networking/networkPolicies`, `Kubernetes.Core/manifests`) | virtual | The resource is the platform's own object |

Your example of a virtual resource was a Kubernetes NetworkPolicy. From 2026-11-18 to 2026-11-24 this section read
"virtual" as "runs no program", and so called an exposure virtual too, which made "virtual" and "one platform only"
two properties. You overruled that reading in two answers: on 2026-11-19, "Virtual resources should come out of the
box as platform specific providers" (decision 17), and on 2026-11-24, in the open-points document, that the five
portable types that run no program are fabric resources. The same day you wrote "Let's go ahead with the rename"
(§1). So there are three kinds, and where a type is declared tells them apart:

| Kind | What it is | Declared through | Types |
| --- | --- | --- | --- |
| **physical** | Cohesion runs a program for it | its own section, or the same section under a platform's section when the type needs what only that platform gives (`app.Kubernetes.VpnGateway.Add` for BookStore's `site-vpn`) | `app.Web`, `app.Database`, `app.IdentityHub`, `app.LogSpace`, `app.ConfigurationStore`, `app.MessageHub`, `app.Rezolvr`, and the low-level `app.Workloads` |
| **fabric** | Portable, and no program of Cohesion's: every platform does the work its own way | `app.Networking` and `app.Storage` | `app.Networking.AddExposure`, `AddGateway`, `AddEgressGateway`, `AddEgressRule`; `app.Storage.AddVolume` |
| **virtual** | A platform's own object. It exists on that platform only and ships with the platform's provider | that platform's section | `app.Kubernetes.AddNetworkPolicy`, `AddPodDisruptionBudget`, `AddManifest` |

Two edges, which are mine to name. "Fabric" is also the word for the three areas under `fabric/` (Workloads,
Networking, Storage), and the low-level `Cohesion.Workloads/workloads` is a type of a fabric area that runs a
program: it is physical, and it is not a fabric resource. And BookStore's `site-vpn` is physical and exists on
Kubernetes only, because it is declared through `app.Kubernetes.VpnGateway.Add`: one platform does not make a
resource virtual.

Your sentence "has nothing to do with cohesion" holds for a virtual resource: Cohesion passes a NetworkPolicy to
Kubernetes and adds nothing. It does not hold for a fabric resource, which is one reason the two needed different
names. The in-process platform has no gateway, so Cohesion's own driver emulates one with a loopback listener and
reports `Emulated=True` (§7.4). What a fabric resource and a virtual one share is that Cohesion runs no program of
its own for either on the target platform.

Your last sentence, "This is how I see a Network Security Group deployment in Azure", is the precedent this document
takes for a virtual resource. A Network Security Group is something the control plane owns and tracks, with an id,
access and a lifecycle, and no program of yours runs behind it. **[Likely]** that this is the reading you meant.

**A fabric or a virtual resource is a resource like any other under the deploy rule.** You decided on 2026-11-19
that the RM serves every resource's API on its one listener, and that a provider ships types and actions and never a
web service (decision 33, §5.2). That holds for a platform's own object too. The provider of
`Kubernetes.Networking/networkPolicies` exposes nothing of its own: `orders-api-ingress` is read, patched and
operated through the routes of §5.2, by the CLI, a pipeline or the UI you will eventually build. You decided the
same day what a deploy does to such a change (decision 34, §6.1). A PATCH of the policy's spec holds until the next
deploy of orders, and that deploy makes the policy exactly what the AppHost declares. **[proposed]** for the rest:
between the two, the PATCH is an override; if someone deletes the policy through the API, the next deploy creates it
again; and a change made to the NetworkPolicy object with `kubectl` is not an override but drift (§7.6). The GET of
the policy does not list the override or say who made it, which you decided on 2026-11-22 (§1). Who sent the PATCH
is in its operation, for as long as that is kept (§5.3).

#### The document does not change in kind

A physical resource's provider plans a `Cohesion.Workloads/workloads` child. That is the fabric primitive v2 already
had, with the same driver contract and the same faults, and the driver still owns every path it renders on the
platform's objects (§7.3). An exposure is still a `Cohesion.Networking/exposures` resource. What changed is who
writes the workload. Before this revision an AppHost declared `Cohesion.Workloads/workloads/orders-api` itself. Now
it declares `Cohesion.Web/applications/orders-api` **[proposed]**, and the workload is that resource's private child,
hidden and locked like a composite's tier (§10.5).

So the examples in §4 to §6 that show a workload still hold, one level down. Someone with write, or on-call with
Operator at an operable key (§10.6), patches the web application's settings, the next deploy of the application
undoes that override (§6.1), and a fault climbs from the private workload to the web application as it climbs from a
tier to a composite (§5.4). **[proposed]** The private workload itself never carries an override. Nobody can patch
it, except the holder of a hold on its owner who still holds `pause` there and holds `private/read` (§7.1, §10.5),
and its spec is what the provider's `Plan` returns from the web application's spec, so it follows that spec when a
PATCH changes it and when a deploy resets it. Declaring a workload directly is still possible through the low-level
`app.Workloads` section, for a program that is not a Cohesion area.

#### What a physical type predefines

Before this revision an AppHost wrote the workload: ports, statefulness, mounts, node pool, requests, storage class.
Now the resource type decides everything that follows from what the resource is:

- its ports and their names, and which of them an exposure takes when it names none;
- a readiness probe, the update strategy, statefulness, its volume, the mount path and the reclaim policy (a
  stateful type keeps its volume when the resource is deleted);
- its default instance count, its default size and its **class**: `stateless`, `stateful` or `edge`;
- what it needs from a platform because of what it is. `VpnGateway` needs the host's network and `NET_ADMIN`. The
  type states that as data, a driver that can give it renders it, and the provider still contains no platform code
  (§7.1).

| Section | Type id | Class | Ports | Stateful | Instances | Default size | Default storage |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `app.Web` | `Cohesion.Web/applications` **[proposed]** | stateless | `http` 8080 | no | 1, or `Scale` | small | none |
| `app.Database` | `Cohesion.Database/databases` | stateful | `sql` 5432 | yes: one volume at `/var/lib/database`, Retain | 1, fixed | medium | 10Gi |
| `app.LogSpace` | `Cohesion.LogSpace/logSpaces` **[proposed]** | stateful | `otlp` 4318 | yes | 1, fixed | medium | 10Gi |
| `app.ConfigurationStore` | `Cohesion.ConfigurationStore/configurationStores` **[proposed]** | stateful | `http` 8080 | yes | 1, fixed | small | 1Gi |
| `app.MessageHub` | `Cohesion.MessageHub/messageHubs` **[proposed]** | stateful | `amqp` 5672 | yes | 1, fixed | medium | 10Gi |
| `app.Rezolvr` | `Cohesion.Rezolvr/resolvers` **[proposed]** | edge | `dns-udp` 53/UDP, `dns-tcp` 53/TCP | no | 1, or `Scale` | small | none |
| `app.Kubernetes.VpnGateway` | `Cohesion.VpnGateway/vpnGateways` **[proposed]** | edge | `ike` 500/UDP, `nat-t` 4500/UDP; no exposure can take either | no | 1; the hatch has `Instances` | small | none |
| `app.IdentityHub` | `Cohesion.IdentityHub/identityHubs` | web tier stateless, store tier stateful | web: `http` 8080; store: `sql` 5432, private | the store tier: one volume at `/var/lib/database`, Retain | web: 1, or `Web.Scale`; store: 1, fixed | web small, store medium | store 10Gi |
| `app.Workloads`, low level | `Cohesion.Workloads/workloads` | stateless unless written | none: the AppHost writes them | as written | 1, or `Scale` | small | none |

Each row is the type's `Predefines` value in the stubs (`SURFACE.md` §3). **[Certain]** The IdentityHub row is the
stubs' too, and it differs from the ports and the mount path that §8.8 and §8.10 were drawn with (the note in §8.8).

**The environment** decides where a class runs and what a size means: `placement.classes` and `placement.sizes`
(§4.3). That is decision 19, which is open.

**The AppHost** says what neither can know: the project, the settings, and a size, an instance count or a disk size
where the type's default is wrong. A whole database is this:

```csharp
var ordersDb = app.Database.Add<Projects.BookStore_Orders_Database>("orders-db", new()
{
    Storage = "50Gi",
    Size = Size.Large,
    BackupBeforeUpgrade = BackupPolicy.Required,
    Lock = ResourceLock.CannotDelete,
    RoleAssignments = [new(ordersDbKeeper, Principal.Group("orders-dba"))],
});
```

`ordersDbKeeper` is a role that the orders AppHost defines above this declaration: `Cohesion.Database Operator` plus
the right to grow the volume (§10.6, §11.2).

Precedence is the environment, then the type, then the hatch. `emit` and `what-if` print each effective value and
where it came from, because the file no longer shows it. The stub prints the part it knows:

```text
Cohesion.Web/applications/orders-api: physical, class stateless, every platform, size small (type default),
    instances 3 to 10 (AppHost); in process 1 (platform rule), hatch Kubernetes block
```

**[proposed]** What the type or the environment decides is never written into spec or into the last deployed document.
Both hold only what the AppHost declared, and the effective value is computed and printed with its source (§6.1,
decision 39). So a field the type predefines is never an override. A value that someone patched is not one more
source in that list either: it is an override, which lasts until the next deploy undoes it. Neither GET nor `what-if`
marks it as one (§6.1).

**In process a physical resource runs one instance, by rule of the platform** (decision 20): programs share one
process and its statics. No line in an AppHost says so. The rule replaces the line that every scaled workload
carried on the builder surface, which was the one use v2 had for an overlay. Every local run prints the effective
count of every physical resource and the reason, and resource status carries the reason, so the rule is a stated
answer and not a silent clamp. **[proposed]** It is not an override either: an override is a difference between spec
and the last deployed document, never between what is declared and what is effective (§6.1). Two more rules of the
same kind: a gateway gets a development certificate in process, and a referenced application's stand-in AppHost is
deployed to the same local ResourceManager.

#### The hatch

The hatch is one block, `WorkloadHatch`, on a physical resource, and one narrower block per tier on a composite
(decision 21). §7.3 maps v2's tiers onto the surface. The hatch has three reaches:

| Reach | What it changes | v2 tier |
| --- | --- | --- |
| 1 | Ports the type does not predefine: `Ports`. On a type that has no `Scale` and is not stateful (`VpnGateway`), also `Instances` | T0 |
| 2 | Typed settings for one platform, in a block per platform: node selector, tolerations, requests and limits, host network, capabilities, the autoscale target, the storage class | T1 |
| 3 | Add-only patches on the object the driver generates, `AddToPodTemplate`, where the environment's `policy.patches` allows them | T3b |

All three on one web application, abridged from the invented `reports` application that exercises every member of
the surface:

```csharp
var reportsApi = app.Web.Add<Projects.BookStore_Reports_Api>("reports-api", new()
{
    Scale = Scale.Between(2, 6),
    Size = Size.Medium,
    WorkloadHatch = new()
    {
        Ports = [new("metrics", 9090), new("syslog", 514, PortProtocol.Udp)],   // reach 1
        Kubernetes = new()                                                       // reach 2
        {
            NodeSelector = new() { ["pool"] = "reports" },
            Requests = new() { Cpu = "750m", Memory = "1Gi" },
            Limits = new() { Memory = "2Gi" },
            AutoscaleCpuPercent = 60,
            AddToPodTemplate = new()                                             // reach 3
            {
                ["/metadata/annotations/prometheus.io~1scrape"] = "true",
                ["/spec/terminationGracePeriodSeconds"] = 45,
            },
        },
    },
});
```

What the hatch cannot change, and how the author finds out:

| What | How the author finds out |
| --- | --- |
| What every type owns: statefulness, mounts, probes, the update strategy, the class | The hatch has no such member, so the line does not compile (CS0117) |
| A port the type predefines | The line throws: "the type already predefines port sql 5432/Tcp. The hatch adds ports the type does not have: remove this one." |
| What this type owns. A stateful type's instance count and autoscale target; `Scale` and `Settings`, which the declaration already has | No such member on that type's hatch (CS0117) |
| What the type needs. `HostNetwork = false` on a `VpnGateway` | The line throws. The hatch merges field by field with what the type needs and cannot take it away |
| A patch to a path that has a typed field, that the driver renders, or that gives a pod privilege | The line throws, with the field to write instead where there is one (§7.3) |
| What the environment forbids: patches where `policy.patches` is `deny`, privilege where `policy.privileged.allow` does not list the application | Admission refuses the document and names the policy |

The same rules hold for a document nobody compiled: the provider's `Validate` fails at emit and at admission with
`FieldOwnedByType`, naming the path and the owner. It also catches what no line can, such as a setting whose key the
type itself sets. They hold for a PATCH too. A PATCH is admitted as a PUT of the resource it would produce (§7.5,
decision 38), so one that sets a field the type owns is refused with the same error and stores nothing.

A provider merges the hatch last. A sketch of the Database provider's `Plan` **[Guessing]** for the member names:
`Class` and `Size` are not on the merged workload spec today.

```csharp
var workload = new WorkloadSpec            // predefined: none of this is in the AppHost
{
    Source = spec.Source, Replicas = 1, Stateful = true,
    Ports  = [new WorkloadPort("sql", 5432)],
    Mounts = [new WorkloadMount(new FabricRef(StorageResourceTypes.Volumes, dataName), "/var/lib/database")],
    Class  = "stateful",                   // [proposed] the environment maps it to placement
    Size   = spec.Size ?? "medium",        // [proposed] the environment maps it to requests and limits
};
workload = spec.WorkloadHatch.ApplyTo(workload, environment.Platform);   // the hatch, last and field by field
```

#### What this changes in v2, and what it costs

1. **Every area ships a resource type that predefines its workload (decision 18, replacing default 15).** BookStore
   alone needs six provider packages that do not exist, and the repository has eighteen areas (§7.8). The cost is
   the count, the author's work per type, and that a ResourceManager must be built with every provider its
   environment uses, which bears on decision 6. **[Certain]** for the six.
2. **Size and placement come from the environment (decision 19, which is open).** A size is coarser than a number.
   `storefront` asked for 100m and 128Mi and now gets `small`, 250m and 256Mi; it runs two instances, so the
   application requests 300m and 256Mi more than before. `messages` requests 512Mi more. Five more resources gain a
   request or a limit they did not have, which changes how the scheduler treats them. No resource gets less than it
   asked for. An exact request is still possible through the hatch, at the price of leaving the paved road for a
   number (`SURFACE.md` §9). **[Certain]**
3. **A reader cannot see what the type decided.** The port, the CPU and memory, the storage class, the probes and
   the VPN's host network are not in the file. Neither is the grant behind a reference: every blind reader lost half
   a point on "what must be true before this reference is admitted". That is the design working, and it is a real
   loss for someone who reads a file without tooling. The mitigations are `emit` and `what-if` printing effective
   values with their source, one printed line per reference with what admission will require, and the type's
   documentation in the IDE (`SURFACE.md` §6). **[Certain]** for the readers' score.
4. **One instance in process is invisible too (decision 20).** A reader who sees `Scale.Between(3, 10)` expects
   three local instances. Only the printed run says one.
5. **The hatch is narrower than the workload an author used to write (decision 21).** That is its purpose. The cost
   is that a need the type did not foresee, and that no typed field or add-only patch covers, has two answers only:
   change the type, or fall back to the low-level `app.Workloads` section and write the whole workload.
   **[Likely]** One example is already known. The builder surface mounted a Kubernetes secret into a workload
   (`SecretMounts`). No block of the sections surface has a secret mount, and a patch to the mounts is refused, so an
   area's program cannot mount a platform secret today. **[Certain]** for the stubs.
6. **The merged fabric contracts grow.** The stubs had to add: several ports on an exposure; an application on
   `FabricRef`; a protocol on a workload port; a range of replicas; a reclaim policy on a volume; reference forms
   for parameters and secrets; the gateway and egress gateway types; and the three environment keys of §4.3
   (`SURFACE.md` §2 and §7). **[Certain]** that the stubs needed each one. **[Likely]** that all of it is additive,
   which is what the fabric rule "specs grow, contracts stay small" allows.
7. **Predefined roles change (decision 29).** `Workloads.Operator` at application scope meant "restart and scale this
   application's workloads". Once `orders-api` is a `Cohesion.Web/applications` resource, its workload is a private
   child, and that role grants nothing there. The answer, which you accepted on 2026-11-21, is a predefined
   `Roles.Operator` at application scope. Each provider maps it to its own actions with the mark `Operate = true`, and
   the role also holds `*/settings/write`, which reaches operable keys only (§10.6).
8. **A privileged type is declared through a platform's section (decision 30).** `site-vpn` is the one physical
   resource in BookStore whose line starts differently, `app.Kubernetes.VpnGateway.Add`, because the in-process
   platform cannot give a program the host's network. `policy.privileged.allow` names the applications that may
   deploy one (§4.3). **[proposed]**
9. **A class places things that are not workloads.** A gateway takes its gateway class, and the egress gateway its
   node pool, from the `edge` class, and neither is a program. That is why the map sits under the environment's
   `placement` and not under a workloads key. **[Certain]** from the parity table in `SURFACE.md` §11.
10. **Three rules of the surface go beyond what v2 states, and each waits for your word.** A declaration acts only
    on this application's own resources (`Target`, `From`, `AppliesTo`). A low-level workload's project is built
    with no area's SDK. A patch cannot give a pod privilege. All three are **[proposed]** (§11.4).

---

## 8. Composite resources: IdentityHub embedding Database (your core question)

### 8.1 The answer

**Yes: both, and the private one is the default.** On 2026-11-22 you asked: "Could we not use both a hidden mechanism
and the design I proposed?" A hub with no database declared gets a private database, which is what this section gave
every hub until that day. An application that declares a database and names it in the hub's `Store` block gets that
database instead, and no private one. Both are built from one package of the hub's.

**What you decided, and what is mine.** §1 records it sentence by sentence. Ten things are yours, seven of
2026-11-22 and three of 2026-11-23: your direction, a database package for the hub's store and a data layer that is
swappable through `IIdentityHubStore`; the card "Approve seven, rewrite the store part", which sent rows 8 and 9 of
§15 back to me, so that they return in a smaller form in §8.6 and §8.9; the card "Both, hidden by default", whose
three sentences are decided (decision 46); the card "Developer writes it", by which the developer writes the project
of a declared database; the card "Yes, ship without it", whose sentence is decided: the declared form ships in the
first version, a restore there is an export and import by hand, and a destructive schema change is approved in the
database program; the card "Yes, locked at first deploy", whose two sentences are decided: once deployed, a hub
cannot switch between the hidden and a declared database, even while empty or on a developer's machine, and to
switch, you delete the hub and deploy it again; the card "In the AppHost, on the hub", by which the durability, the
memory, the size and the disk of the private database are written in the hub's `Store` block in the AppHost (row 8
of §15; §8.6); the card "SDK builds it at publish" of 2026-11-23, by which the SDK builds the program of a private
database in a process of its own when the developer publishes the hub (row 9 of §15; §8.9); your message of the same
day, "let's go with Option A", by which that program runs a small host of IdentityHub's own and not the Database
area's host (row 9 of §15; §8.4, §8.9); and the card "The hub's package supplies it" of the same day, by which the
one line of a declared database's program passes no database name and the hub connects to the name its package fixes
(decision 46; §8.3, §8.10). One rule that §8 uses is yours as well and is decided outside §8: inside one application
the RM creates or updates a hub only once the database it reads is Ready, and across applications your pipeline
orders them (decision card, "References set the order", 2026-11-23; decision 47; §6.2, §8.8). Everything else that
this revision adds to §8 is mine and **[proposed]**: every name, every spelling, every line of code, every other
rule and every consequence, the package's name and the word `shared` included. What §8 states of decisions 35, 37,
38 and 42 and of the deploy rule of 2026-11-19 stays decided, as it is marked where it stands. The shape of the
declared form comes from the store design document. There too one point is yours, that the hub's schema reaches a
Database through a hub package extension that the Database program calls, and the rest is proposal.

Your App Configuration intuition is right. The customer sees one resource type,
`Cohesion.IdentityHub/identityHubs`. What the type's provider lays out underneath depends on one line of the AppHost.
In order of importance:

1. **One package holds identity's schema.** `Assimalign.Cohesion.IdentityHub.Sql.Schema` declares the hub's SQL
   schema once, on the Database area's schema library, and gives one extension on a SQL engine builder:
   `engine.AddIdentityHubDatabase()`. The call passes no database name: the package fixes it, as you decided on
   2026-11-23 for the developer's line (§1). Whoever runs the engine makes that one call, and the engine creates the
   database and applies the schema during its build, before any listener accepts. Nothing else in Cohesion declares
   identity's tables (§8.4).
2. **With nothing declared, the hub gets a private database.** It is the store tier this section already had: beside
   the **web tier** the provider lays out a **store tier**, each with its own compute, disk and network, as private
   children the customer never manages. Its mechanism stays as it was: the provider's `Plan`, the `Store = new() {
   ... }` block, the two placements `embedded` and `dedicated`, and for the dedicated one a generated two-line
   program over the hub's own entry. One thing changes: the tier's engine host no longer builds the schema itself.
   It calls the package's extension. So "built from your package" means this, by my reading: only the schema comes
   from your package. That the private database runs the hub's own small engine host and no Database program you
   decided on 2026-11-23 (§1, the block on which host that program is built on). So the two forms do not share a
   host. That they share the schema, the engine and the backup format is my design and **[proposed]** (§8.4, §8.9).
3. **Declaring a database and naming it in the hub's `Store` block replaces the private one.** The developer then
   writes three projects. That is how I read your sketch, and for the database's project you decided it on
   2026-11-22 (§1). The hub's Program.cs does not change. A Database program has one line, which calls the package
   (§8.3). The AppHost declares the database with `app.Database.Add(...)` and writes `Store = new() { Database =
   identityDb }` on the hub (§8.5). The provider then plans the web tier and a reference to the database, and
   nothing else: no store volume, no store workload, no store credential and no store image in the plan (§8.8). The
   hub finds the database through that reference and presents the database's own credential, as any consumer of a
   database does (§8.10). The Database program's engine applies the schema each time that program starts. Within one
   application the database is deployed first and the hub waits for it: you decided that order on 2026-11-23
   (decision card, "References set the order"; §6.2, decision 47). Each hub replica checks at start that the
   database carries a schema it can serve against, and reports a condition instead of serving when it does not
   (§8.8). This is a third placement, `shared`. The word is the store design document's, and it describes the
   Database resource: the application declares it and operates it as a database, and its program may hold other
   databases. It does not mean that anything else reads the hub's database.
4. **Each form has its price.** The private database costs what it always did: the SDK builds a second image that
   nobody wrote, which only the dedicated placement runs, and in both placements every change to the store is an
   outage of the hub. A declared database costs more, and in other places: §0, point 23, has the short list, and
   §8.13, points 5 to 13, the full one.

The three placements side by side. The first two columns are the private database, as this section described it
before 2026-11-22. The third column is the declared database:

| | Private database, `embedded` | Private database, `dedicated` | Declared database, `shared` |
| --- | --- | --- | --- |
| Who declares the database | Nobody. The hub's type lays it out | Nobody. The hub's type lays it out | The application author: `app.Database.Add(...)`, named in the hub's `Store` block |
| Who writes its program | Nobody. It is one more host service in the hub's web process | Nobody. The SDK builds it when the hub is published, and it runs a small host of the hub's own: you decided both on 2026-11-23 (§1). That it is one call into the hub's own entry is my count of what you chose with your answer on the host, because my two answers showed it to you before you chose (§1). **[proposed]**: every name (§8.9) | The developer, as you decided on 2026-11-22 (§1): a Database project whose program has one line that calls the package (§8.3) |
| Where its settings are written | The hub's `Store = new() { ... }` block. For durability, memory, size and disk you decided that on 2026-11-22 (§1). That the backup policy and the hatch are in the same block is mine, and every spelling is **[proposed]** | The same block, on the same terms | On the database's own declaration: storage, size, backup policy and hatch. In the Database program: durability and buffer pool, which a database declaration has no member for |
| Who applies the schema | The store service's engine build, in the web process | The store tier's engine build, in its own process | The Database program's engine build |
| Who backs it up before an upgrade | The hub's provider, as `BackupBeforeUpgrade` in the `Store` block says. The database shares the hub's process, so a backup runs before every release of the hub (rule R4, §8.11) | The hub's provider, as the same member says. Before the store's program changes, the outgoing version of it runs a backup (rule R6, §8.11) | The Database resource, as `BackupBeforeUpgrade` on its own declaration says. What that member does for a database is not written in this document yet (§15, open questions) |
| Who may restore it | `Cohesion.IdentityHub Administrator`, with the hub's `restore` and `rollback-store`, on a held hub (§8.11) | The same | Nobody through the RM today. The hub's two actions are refused with `StoreNotOwned`, and this document gives a database no `restore` |
| How the hub authenticates to it | With no credential. Only its own process can dial the in-memory listener | With one 32-byte key per composite, generated inside the platform, over TLS pinned to a per-composite certificate | With the database's own credential, read from its `connectionSecret` output through the reference, as any consumer reads it |
| How many web replicas | 1, because the one process that holds the data is the web process (rule R1, §8.11) | Above 1 once the web tier is stateless, which means that it keeps its signing key and its device codes outside its own process (rule R3, §8.11) | Above 1 under the same rule |

In all three the same extension declares the database, and the SQL engine applies the schema during its build.

What changed from your first sketch, the one with `UseSqlDatabase(...)`, still holds, in all three placements unless
a point says otherwise:

1. **The type decides the layout, not Program.cs.** The provider's pure `Plan(type, apiVersion, spec, environment)`
   returns the tiers, their ports, volumes, credentials and start order, or for a declared database the web tier and
   the reference. The RM knows the whole topology at PUT, without running or capturing any user code. **[Likely]**
2. **`UseSqlDatabase(...)` stays, but it configures client-side behaviour only.** Store-process settings, sizing and
   disk are deployment spec. For the private database they are written in the `Store = new() { ... }` block of the
   AppHost's IdentityHub declaration. You decided that on 2026-11-22 for its durability, memory, size and disk
   (decision card, "In the AppHost, on the hub"; §1). For a declared database the disk, the size, the backup policy
   and the hatch are on the database's own declaration, and durability and the buffer pool are set in the Database
   program for now, which is an open question of §15 (§8.6). That the verb stays for client-side behaviour is mine.
   Nodes come from the environment's `stateful` class (§4.3).
3. **The private database runs in one of two placements from the same images.** *Embedded*: one more host service in
   the web process, on an InMemory transport. *Dedicated*: its own stateful workload. The environment constrains
   which, the AppHost may pin one, and the program never chooses. The sections surface has no spelling for the pin
   yet (§8.5). A declared database is neither pinned nor constrained in that way: naming it is the choice (§8.2).
4. **"Code-generate the database application" survives as generated packaging, for the private database.** When you
   publish, the SDK generates a two-line program that calls IdentityHub's own store entry, and builds it as a second
   image. It contains no consumer code and no generated database logic (§8.9). That the SDK builds it at publish you
   decided on 2026-11-23 (decision card, "SDK builds it at publish"; §1). That the program runs a small host of the
   hub's own you decided the same day (§1, the block on which host that program is built on). That it is one call
   into the hub's own store entry is my count of what you chose with that answer, because my two answers showed it
   to you before you chose, and the entry's name is **[proposed]**. With a declared database nothing is generated
   for the database: the developer's Database project is the program. Whether the hub's own publish still builds the
   second image then is an open question of §15.

### 8.2 Who decides what

| Decision | Who | Where | Power over placement |
| --- | --- | --- | --- |
| Which tiers exist; their ports, mounts, statefulness, class and default size, which is what §7.10 calls predefined; allowed placements; the type's default | Type author (Cohesion) | `IdentityHub.ResourceProvider` plus one shared topology file | Sets the allowed set |
| Identity's SQL schema, in every placement **[proposed]** | Type author (Cohesion) | The hub's database package, `Assimalign.Cohesion.IdentityHub.Sql.Schema` (§8.4) | None |
| The name of the hub's database inside the engine. That the hub's package supplies it: **decided by you, 2026-11-23** (decision card, "The hub's package supplies it"; §1). Its value, `identity`: **[proposed]** | Type author (Cohesion) | The hub's database package (§8.4) | None |
| How IdentityHub uses its store: timeouts, pool, retention | Program author | `UseSqlDatabase(...)` in Program.cs | None |
| Replicas, sizes, store-process settings, storage, each tier's hatch, and the placement pin once the surface has a member for it | Application author | `app.IdentityHub.Add<Projects.X>("identity", new() { ... })` in the AppHost, which becomes spec | Chooses within the allowed set |
| Whether the hub's data lives in a private database or in a database the application declares **[proposed]** | Application author | `Store = new() { Database = identityDb }` on the hub's declaration, beside the database's own `app.Database.Add(...)` (§8.5) | Chooses `shared`. Naming the database is the whole choice, and no allowed set is asked |
| For a declared database: its engine, its durability and buffer pool, and what else runs in its program **[proposed]** | The developer of the Database project | Program.cs of the Database project (§8.3) | None |
| Allowed placements and the default per tier kind; isolation; driver capabilities; where the `stateful` class runs and what each size means (§4.3) | Environment | The environment resource | Constrains the two private placements. It is not asked about `shared` |

**Resolution at the first PUT:**
- **[proposed]** First, if the spec names a database (`spec.tiers.store.database`), the placement is `shared` and its
  source is `AppHost`. The next three steps do not run. The environment's `statefulTiers.allowed` is not consulted,
  because no stateful tier is created. The environment governs the Database resource by its own rules: the `stateful`
  class and the sizes (§4.3).
- Otherwise the allowed set is `type.allowed ∩ environment.allowed`.
- A pin outside it fails with `PlacementNotAllowed`, naming both sources.
- Without a pin, the environment's default applies if allowed, otherwise the type's default.
- The RM records the result in `status.tiers.store.placement`, with its value, its source and the time it was
  decided. It is never recomputed: a later change to the environment's default does not move an existing
  store, and neither does a deploy whose document leaves placement out.
- An unmanaged run (`dotnet run --project Acme.Identity`) is always embedded, whatever an AppHost declares, because no
  AppHost takes part in it.

**"Declaring a database replaces it" holds at the first deploy.** The card's sentence is decided, and so is the
lock: on 2026-11-22 you chose "Yes, locked at first deploy", and the card said "Once deployed, a hub cannot switch
between the hidden and a declared database, even while empty or on a developer's machine. To switch, you delete the
hub and deploy it again." (§1). Mine and **[proposed]** are the moment inside the first deploy, the code, and the
refusal of another database for a hub that already names one. The form is fixed during the hub's first deploy, at
the moment its data is initialized. For a private database that is when the store first comes up with identity's
schema applied. For a declared one it is when a hub replica first passes its check against the database (§8.8).
Either happens before any user exists, so a hub with nothing in it is fixed too, and so is a hub on a developer's
machine (§8.13, point 6). A first deploy that fails before that moment fixes nothing. This document calls the moment
the hub's first data. From then on, where the hub's data lives is frozen in both directions (rule R2, §8.11). A
document that adds `Store.Database` to a hub on a private database is refused with `PlacementImmutable`, and so is
one that removes it from a hub on a declared one, or that names another database there. The first version ships no
move between the two forms. To change form, the hub is deleted and deployed again, and by my reading its data does
not come along (§8.13, point 6). Whether a later version lets a team switch a running hub over, with its data, is an
open question in §15: that is a data migration nobody has designed.

**Why the record is status and not spec** (§6.1; decision 35, decided by you on 2026-11-21). The earlier draft wrote
the result into spec, as a field that only the RM wrote. Under your rule of 2026-11-19 a deploy makes spec exactly
what the document says. The identity document leaves placement out, so every deploy would have sent that field back to
its default and worked the placement out again, which is the opposite of "never recomputed". So the RM and providers
never write the spec of a resource that a document declares. What the RM decides once and must remember is status,
which no deploy and no PATCH writes. A pin that an AppHost writes, once the surface has a member for it (§8.5), is
spec like any other declared field, and the record then says that the placement came from the AppHost.
**[proposed]** A declared database is the first such field. The document names the database, so
`spec.tiers.store.database` is spec, every deploy says it again, and nothing has to be remembered to plan it. The
record still exists for it, with the value `shared` and the source `AppHost`, so that one place answers where a hub's
data lives.

### 8.3 What the program author writes

The hub's program is the same file in all three placements:

```csharp
// Acme.Identity/Program.cs (Sdk.IdentityHub). The same program serves every placement.
var builder = IdentityHubApplication.CreateBuilder(args);
builder.AddAudience("api://orders");
builder.AddClient("orders-api", client => { /* grants, credentials */ });

builder.UseSqlDatabase(store =>               // IdentityHub-owned options. No Database type is visible.
{
    store.StatementTimeout     = TimeSpan.FromSeconds(15);
    store.PoolSize             = 32;
    store.DeletedUserRetention = TimeSpan.FromDays(30);
});

await builder.Build().RunAsync();
```

"No Database type is visible" is true of this file in every placement, the declared one included: the hub's program
never names the database, the engine or the program that runs it. Since 2026-11-22 it is no longer true of everything
the hub ships. The hub's database package shows a Database type on purpose (§8.4).

**The data layer is swappable, as you directed.** `UseSqlDatabase(...)` registers the SQL implementation of
`IIdentityHubStore`, the seam that is merged in the IdentityHub area root with five data members. **[Certain]** for
the seam. The verb is this design's: `IdentityHub.Hosting` has no store verb on main yet. Another data layer
implements that interface in the hub's program, and you wrote that "One data layer may have no schema while the other
may have one." What is missing is on the AppHost's side: it has no word yet for "this hub brings its own store, lay
out no database". Such a hub still gets the private database laid out, and pays for a disk it does not use. That is
an open question in §15, and I propose no spelling for it.

**With a declared database there is a second program, and the developer writes it.** In your sketch it is the folder
`/IdentityHubDatabase`, which "Runs builder.AddSql(engine => engine.AddIdentityHubDatabase())". That the developer
writes it was my reading of the sketch, and you decided it on 2026-11-22 (decision card, "Developer writes it"; §1).
The spelling of its one line stays **[proposed]**, but for one thing that you decided on 2026-11-23: the line passes
no database name (decision card, "The hub's package supplies it"; §1). In BookStore it is the project
`BookStore.Identity.Database`:

```csharp
// BookStore.Identity.Database/Program.cs (Sdk.Database). It exists only because the AppHost declares identity-db.
var builder = DatabaseApplication.CreateBuilder(args);
builder.AddSql("main", engine => engine.AddIdentityHubDatabase());   // the one line: the package's extension
await builder.Build().RunAsync();
```

- **One name more than in your sketch, and the API on main forces it.** `AddSql(string name,
  Action<SqlDatabaseEngineBuilder> configure)` is the only overload, so the engine has a name, here `main`. Your
  card of 2026-11-23 said of it: "The engine's name is not part of this choice." A SQL database holds one declared
  schema, whose name must equal the database's, so the extension declares a whole database, and that database has a
  name. It never adds tables to one of the developer's own databases. **[Certain]** for both facts. Who supplies
  that name you decided on 2026-11-23 (decision card, "The hub's package supplies it"; §1): "The developer's line
  passes no database name, as in your sketch." and "The hub connects to the name its package fixes." Until then this
  document passed the name as an argument of the line, the store design document's proposed spelling. With it
  exactly one value worked, and a developer who typed the resource's name there, `identity-db`, would have got a hub
  that does not serve. **[Likely]** The cost of your answer is the card's: "Cost: the program does not show it."
  Mine and **[proposed]** stay the name's value, `identity`, the extension's own name and the engine's name, `main`.
  Main has a form for a name that the caller does not type: `AddDatabase(SqlSchema schema)` declares "the database
  named by the schema". **[Certain]** The name is one fixed value in every application, and changing that value in a
  later version of the package is not designed. An engine refuses a second database of a name it already declares,
  ignoring case. **[Certain]** So the databases of two hubs do not fit in one engine: the second call is refused.
  The card's reason named that case: "Not designed in either: telling a hub another name, as two hubs' databases in
  one engine would need." That is an open question in §15.
- **As written, the one line opens no SQL port.** On main an engine carries a server only where its builder calls
  `AddServer`. The two fixture programs of `Database.Testing`, the area's only fixtures that build a Database
  application, make that call, and so do the two Database project templates. The call the two templates make is not
  the call a managed program needs. Each sets a listener from the program's own configuration, `Database:Endpoint`,
  with the default `cohesion-db://localhost:5740`, and on main a listener that the options set wins over the
  platform's endpoint. **[Certain]** So a managed program that copied the template's call would listen where its own
  configuration says, by default on loopback, and not on the port its resource was given. **[Likely]** The call that
  takes the platform's endpoint is the one that sets no listener. `Database.Hosting` runs the servers its engines
  carry and adds none. **[Certain]** for main as of 2026-11-23. So a program that holds only this line creates the
  database and accepts no SQL connection, and the hub cannot reach it. **[Likely]**: nobody has run it. On main that
  program would also report itself healthy. The host's readiness check reads the host's state only: once the
  application has started it answers Healthy, with the text "All database servers are accepting connections.",
  whether or not any engine carries a server (`DatabaseApplicationContext.CheckReadiness`). No check in
  `Database.Hosting` refuses an application with no server. **[Certain]** read in code. So a readiness probe built
  on that check would show a declared database as ready while nothing can connect to it. **[Likely]** This document
  does not say what the Database type's readiness probe is for a declared database, or what the RM shows for one
  that listens on nothing. None of BookStore's three Database programs makes the call, the ones of `users-db` and
  `orders-db` included. So the gap is the Database type's and not only this line's: the type predefines a `sql` port
  (§7.10), and until 2026-11-24 this document did not say who opens it. It can be the program, whose one line then
  grows a call. Your card of 2026-11-22 on who writes this project said "whose one line calls the hub's package, as
  BookStore now shows". I had not seen this gap when I wrote that sentence, so that answer would change what the
  card described. By my reading it would not change what you decided, which is who writes the project. It can be the
  hub's package, whose extension the hub's own store service also calls before it adds a server of its own (§8.4),
  so the extension would have to tell its callers apart. That answer covers `identity-db` only: the programs of
  `users-db` and `orders-db` do not call the hub's package. Or it can be the Database area's host, for every engine
  of a managed program. On main that host references no model's package, a server is created by its model's package,
  and a built engine takes no further server, so the host cannot add one as it stands. **[Certain]** Two things can
  be done on main as it stands. The SQL package's `AddSql` creates the engine's builder, runs the program's callback
  and builds the engine, so that package can add a server where the callback added none, with no new reference in
  the host. **[Certain]** for the shape of the code, **[Likely]** that it is where a default would go. And the host
  reads each built engine's servers, so it can refuse a managed program whose engine has none, with a message that
  names the missing call. **[Certain]** that it reads them; the check itself does not exist. A default has one more
  case to settle: the platform's endpoint is looked up by the model's name, `sql`, so two SQL engines in one program
  would both be given the same endpoint. **[Certain]** for the lookup. **[Likely]** the second server then fails to
  bind. The Web area's host on main works the other way from the Database area's: a Web program that writes no
  server gets a default one. **[Certain]** Two defaults on main matter to whoever adds it. A server whose options
  set no listener takes the platform's `sql` endpoint over plain TCP, where the program is managed and the platform
  assigns that endpoint. Where either is missing, the engine's build refuses the server and the program's `Build()`
  fails. A server whose options set no authenticator admits every connection (`DatabaseAuthenticator.AllowAll`).
  **[Certain]** for all of it. The server call is also where a developer makes choices today. A SQL server's options
  carry the listener, the authenticator, the limit on sessions, the authentication timeout, the idle timeout and two
  drain timeouts, and a builder may add more than one server. **[Certain]** So a server that Cohesion adds by
  default needs another place where a program sets these, and a rule for when a server the program wrote makes the
  default step back. Neither is designed. Main already has the way to write your own server: the two `AddServer`
  forms of the engine's builder. So in a managed program the shortest call that opens the port, `engine.AddServer(_
  => { })`, would serve identity's data without TLS and without a credential check, and outside one the same call
  stops the program. On main "managed" means that `COHESION_GATEWAY` is set, the variable that §12.3 removes, so the
  first default has to change with it. This document does not say what makes a developer's Database program serve
  TLS and check the credential that its resource hands to its readers (§8.10). Who opens the port you answered on
  2026-11-24: "The developer should open the port on the application side (within code)." (§1). So the program's
  line grows a call, which is the first of the answers above, and neither IdentityHub's package nor the Database
  area's host adds a server. You also said why you had deferred the card: "I wasn't sure how the port mapping should
  work. The application code may bind to a port, but it doesn't mean it is exposed." That is open, and nothing here
  designs it: how the port that a program binds becomes the port its resource is reached on, and what exposes it.
  BookStore's three Database programs still make no such call, because the call that a managed program should make
  is not designed. The rest stays an open question in §15.
- **It is an ordinary Database program, on the Database area's own host.** It is the developer's code, and the
  developer may add to it: other databases in the same engine, the engine's options. That is my consequence of your
  answer of 2026-11-22, by which this project is the developer's (§1). It is **[proposed]**, and it is also a cost
  (§8.6).
- **What a host must set, it sets in the callback of the same extension:** `engine.AddIdentityHubDatabase(database
  => { ... })`, with the provisioning mode and the approved hash of a destructive schema change (§8.11). The
  engine's durability and buffer pool are set on the engine's options, in this program, because a database
  declaration in the AppHost has no member for them (§8.5). The overload with a callback is mine and **[proposed]**:
  it is not in the card, and your sketch wrote the call without one. Written in this program it is still the
  developer's line, so by my reading of your card it passes no database name. That the hub's own callers of the same
  overload pass none either is my consequence (§8.4).
- **The project references the package and nothing else of the hub.** The package references `Database.Sql` and never
  `IdentityHub.Hosting`, so a Database program does not pull in the hub's runtime.
- **An SDK trap, untested.** `Sdk.Database` reads schema declarations from the project's own source, and a Database
  project that holds nothing but this line has none. With the default it builds, and it gets no schema artifact for
  the hub's database. Its build stops with `COHDBSDK101` only when the project sets `CohesionDatabaseProject` to
  `true` (§12.1). **[Likely]**, from the store design document and the SDK's targets on main.

### 8.4 What the facade author writes, in `IdentityHub.Hosting`

```csharp
namespace Assimalign.Cohesion.IdentityHub.Hosting;

// Client-side behaviour only. The process that runs Program.cs reads all of it, in every placement.
public sealed class IdentityHubSqlStoreOptions
{
    public TimeSpan StatementTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public int PoolSize { get; set; } = 16;
    public TimeSpan DeletedUserRetention { get; set; } = TimeSpan.FromDays(30);
}

public sealed partial class IdentityHubApplicationBuilder
{
    private readonly IdentityHubSqlStoreOptions _store = new();

    // Selects the SQL data layer, the SQL implementation of IIdentityHubStore, and configures it. It never creates,
    // removes or places a database: where the data lives is the type's and the AppHost's.
    public IdentityHubApplicationBuilder UseSqlDatabase(Action<IdentityHubSqlStoreOptions>? configure = null)
    {
        EnsureNotBuilt();
        configure?.Invoke(_store);
        return this;
    }

    public IdentityHubApplication Build()
    {
        EnsureNotBuilt();
        // Managed: COHESION_TIER_STORE_PLACEMENT must be present, or Build throws. Never fall back to a fresh
        // local store, which would split the data in two.
        StoreBinding store = StoreBinding.FromEnvironment(IdentityHubTopology.StoreTier,
            unmanagedEngineRoot: Path.Combine(ResolveDataPath(), "store", "engine"));

        if (store.Placement is TierPlacement.Embedded)
        {
            var listener = new InMemoryConnectionListener();     // only this process can dial it
            // Registered before the endpoint, so it starts first. Settings come only from COHESION_TIER_STORE_SETTING__*.
            Services.AddSingleton<IHostService>(_ => IdentityStoreService.Create(
                StoreProcessSettings.FromTierVariables(), store.EngineRoot, listener,
                authenticator: null, provisioning: SqlProvisioningMode.Apply));
            Services.AddSingleton<IIdentityHubStore>(_ =>
                IdentityStore.Connect(new InMemoryConnectionFactory(listener), _store));
        }
        else   // dedicated or shared: a URL, a trust bundle and a credential path, whoever runs the engine
        {
            Services.AddSingleton<IIdentityHubStore>(_ => IdentityStore.Connect(
                TierTransport.TcpTls(store.Url, store.TrustBundlePath), store.CredentialPath, _store));
            // [proposed] Shared only: before the endpoint is registered, the replica reads the schema's version row.
            // On a mismatch it reports SchemaCurrent=False, reason DatabaseSchemaMismatch, and does not serve (§8.8).
        }
        return BuildCore();   // today's Build: the identity endpoint is registered last
    }
}

// The whole program of a dedicated store tier. It runs no consumer code.
[EditorBrowsable(EditorBrowsableState.Never)]
public static class IdentityHubTiers
{
    public static Task<int> RunStoreAsync(string[] args) => IdentityStoreHost.RunAsync(args);
    // args: (none) serve · "backup" · "export <dir>" · "import <dir>" · "verify"
}

// The private database's engine host. Shared by its two placements, and by the ResourceManager.
// It no longer declares the schema: the hub's database package does, and this is one of its three callers.
internal sealed class IdentityStoreService : IHostService
{
    public async Task StartAsync(CancellationToken ct)
    {
        SqlDatabaseEngineBuilder engine = SqlDatabaseEngine.CreateBuilder("identity");
        _settings.ApplyTo(engine.Options);                    // durability, buffer pool, checkpoint interval
        engine.Options.RootPath = _engineRoot;                // <mount>/engine, never the mount point itself
        engine.AddIdentityHubDatabase(database =>             // [proposed] the same call a Database program makes
        {
            database.ApprovedDestructiveSchemaHash = _settings.ApprovedDestructiveSchemaHash;
            database.Provisioning = _provisioning;            // Apply for the store; Verify for an RM serving process
        });
        engine.AddServer(o => { o.Listener = _listener; o.Authenticator = _authenticator; o.MaxSessions = _settings.MaxSessions; });
        _engine = await engine.BuildAsync(ct);
        _agent.Report(StoreConditions.From(_engine));        // SchemaCurrent, or the hold from DatabaseInstance.Provisioning
    }
}
```

**The hub's database package.** That there is such a package, and that a database's program calls its extension, is
yours (§8.1), and so is the decision of 2026-11-23 that the second point names: the developer's line passes no
database name. The package's name, every other spelling and everything else in this list are mine and
**[proposed]**:

- **What it is.** `Assimalign.Cohesion.IdentityHub.Sql.Schema`, the advisory name from the store design document. It
  declares identity's schema on the Database area's schema library, `Database.Sql.Schema`, and holds nothing else of
  the hub: no host, no listener, no option of the store process.
- **What it gives.** One extension on `SqlDatabaseEngineBuilder`. `engine.AddIdentityHubDatabase()` declares one
  whole database with identity's schema in it, under the one name that the package fixes. That the developer's line
  passes no name, and that the hub connects to the name the package fixes, is your decision of 2026-11-23 (§1). Mine
  are that the package's other callers pass none either, that the name's value is `identity`, and that the package
  keeps it in one place that the extension and the hub's SQL data layer both read. The overload with a callback,
  `engine.AddIdentityHubDatabase(database => { ... })`, sets what a host must set and a developer usually leaves
  alone: `database.Provisioning` and `database.ApprovedDestructiveSchemaHash`.
- **Who calls it.** Three callers, one call: `IdentityStoreService` above, for the private database in both its
  placements; the same service inside the ResourceManager (§8.12); and the developer's Database program, for a
  declared database (§8.3). Where the call runs in `Apply` mode, the SQL engine creates the database when it does
  not exist and applies the difference to the schema during its build, before any listener accepts. **[Certain]**
  that the engine works that way on main. That is the private database and a declared one. The ResourceManager's
  serving process makes the call in `Verify` mode, which runs no DDL and creates nothing, and its `migrate` task is
  what applies (§8.12, §9.4).
- **What it references.** `Database.Sql`, and never `IdentityHub.Hosting`. `Database.Sql` does not reference
  `Database.Hosting` **[Certain]**, so the package pulls neither runtime module into its caller.
- **Where a Database type is visible.** Here, and on purpose: the extension's receiver is a Database engine builder.
  That is the point of the package, and it is the one exception to "No Database type is visible".

What stays true of `IdentityHub.Hosting`:

- `IdentityStoreHost.RunAsync` is an internal host in the same library. It holds only `IdentityStoreService`, a
  TCP+TLS listener, a `SharedSecretDatabaseAuthenticator`, the tier's health port (§8.8), and settings read from
  `COHESION_TIER_STORE_SETTING__*`. It references no `Database.Hosting`. That avoids the module's `COHESION_GATEWAY`
  endpoint coupling, which is the HTTP health listener of §8.9 under another name: **[Certain]** on `main` as of
  2026-11-22 the module reads that variable only to bind the listener on the platform's `http` endpoint. It also
  keeps `Database.Hosting` and `Web.Health` out of the closure. That the private database runs on a small host of
  the hub's own, and not on the Database area's, is **decided by you, 2026-11-23** (§1, the block on which host that
  program is built on). The card said what that host adds to the small service: "a TLS listener, a credential check
  and a health port". Mine and **[proposed]** are its names, the names of the variables it reads, that the check is
  a shared secret, and the routes of the health port. A declared database runs on the other one: the developer's
  Database program is built on `Database.Hosting`, as every Database program is. Of the two reasons this document
  first gave for a host of the hub's own, the first does not last: phase 4 takes the `COHESION_GATEWAY` binding out
  of `Database.Hosting` (§13). The second is two assemblies (§8.9, the table's row on the Database area's host).
  **[Likely]** A third reason carries more than those two, for the default embedded run: on this host the private
  database is the same `IdentityStoreService` in both of its placements, reading the same
  `COHESION_TIER_STORE_SETTING__*`. The dedicated one puts a TCP+TLS listener where the embedded one has an
  in-memory listener, and adds a credential check and a health port, so the default embedded run and a dedicated one
  differ by less than they would on two hosts. The `local-prodlike` profile (§11.3) runs the dedicated tier's real
  artifact on either host, and on the Database area's host a dedicated run would match a declared database's
  instead. §8.9 keeps what running the private database on the Database area's host would have brought. You did not
  choose it.
- `SqlProvisioningMode.Verify` exists and runs no DDL, and the mode is set per database, on
  `SqlDatabaseBuilder.Provisioning`. **[Certain]** An earlier revision called that setter new Database work. It is on
  main.
- `IdentityHub.Hosting` takes the Database packages as a **private pair**: `CohesionPrivateProjectReference` to
  Database.Sql, Database.Sql.Client, Database.Client, Database.Security and Connections.InMemory, plus about 16 to 18
  `CohesionFrameworkPrivateAssembly` entries in `App.IdentityHub`. No Database type appears in its public surface.
  **[Certain mechanism; Likely count]** **[proposed]** It takes the hub's database package the same way, privately,
  so that sentence stays true of `IdentityHub.Hosting` and of the hub's Program.cs.

### 8.5 What the application author writes, and what everyone else sees

The sections around this one keep the names they were drawn with: the program `Acme.Identity`, the application
`acme`, the namespace `acme-identity`. Here the application is `identity` and the project is
`Projects.BookStore_Identity_IdentityHub`. The mechanism is the same, and only the names differ.

**The default first: a hub that names no database.** It gets a private database, and the `Store` block configures
it. This is the hub's declaration as BookStore's identity AppHost held it until 2026-11-22:

```csharp
app.IdentityHub.Add<Projects.BookStore_Identity_IdentityHub>("identity", new()
{
    Settings = new() { ["Federation:Upstream:Authority"] = corporateAuthority },
    Web = new()
    {
        Scale = 2,                                            // allowed once the web tier is stateless (rule R3)
        Exposure = new() { Gateway = publicGateway, Host = identityHost },
    },
    Store = new()
    {
        Storage = "20Gi",
        Size = Size.Large,                                    // the environment maps a size to requests and limits
        Durability = IdentityHubStoreDurability.GroupCommit,
        BufferPool = "256Mi",
        BackupBeforeUpgrade = BackupPolicy.Required,
    },
    Lock = ResourceLock.CannotDelete,
    AllowBind = ["platform", "users", "orders", "storefront"],   // the applications that may reference it
});
```

A hub that writes no `Store` block at all gets the same private database with the type's defaults: size medium, a
10Gi disk, no backup before an upgrade. A run prints the hub as `a composite of web and store`, with the store's
size, storage, durability, buffer pool and backup policy and where each value came from. Every line above is still a
line of a compiled program of the surface. The `Store` lines are now compiled in its spellings program, on a hub
named `reports-identity` (`SURFACE.md` §4.6).

**A declared database** **[proposed]**. BookStore's identity AppHost, whole, as it is since 2026-11-22. It is the
third of your three folders, `/IdentityHubAppHost`, which "Allows the users to run builder.Database.Add( /* adds the
identity hub database */)". That BookStore takes this form and not the default is my choice for the example, and
not your decision (§1):

```csharp
using Assimalign.Cohesion.Fabric.Providers;

var app = CohesionApplication.CreateBuilder("identity", Platforms.InProcess, Platforms.Kubernetes);

var corporateAuthority = app.Environment.Parameter("corporateAuthority");
var identityHost = app.Environment.Parameter("identityHost");

var networkingApp = app.Environment.Application("networking", localStandIn: Projects.BookStore_Networking_AppHost);
var publicGateway = networkingApp.Networking.GetGateway("public");

var identityDb = app.Database.Add<Projects.BookStore_Identity_Database>("identity-db", new()  // like orders-db
{
    Storage = "20Gi",
    Size = Size.Large,
    BackupBeforeUpgrade = BackupPolicy.Required,
    Lock = ResourceLock.CannotDelete,
    RoleAssignments = [new(Roles.Database.Operator, Principal.Group("identity-dba"))],
});

app.IdentityHub.Add<Projects.BookStore_Identity_IdentityHub>("identity", new()
{
    Settings = new() { ["Federation:Upstream:Authority"] = corporateAuthority },
    Web = new()
    {
        Scale = 2,
        Exposure = new() { Gateway = publicGateway, Host = identityHost },
    },
    Store = new() { Database = identityDb },                  // the whole statement: this hub has no store tier
    Lock = ResourceLock.CannotDelete,
    AllowBind = ["platform", "users", "orders", "storefront"],
});

app.Authorization.AddRoleAssignment(Roles.IdentityHub.Operator, Principal.Group("identity-oncall"));

return await app.RunAsync(args);
```

The run now prints two declarations. The hub is `a composite of web`, and where the store's values stood it prints
`store placement shared (AppHost): reads Cohesion.Database/databases/identity-db, no store tier`.

Since 2026-11-21 `Roles.IdentityHub.Operator` no longer holds `actions/*`. It holds the type's `read`, the actions
its provider marks `Operate` and `settings/write`. The four Sensitive actions (`rotate-signing-key`,
`approve-schema-change`, `restore` and `rollback-store`) belong to `Cohesion.IdentityHub Administrator`, which an
environment's access file assigns (§7.1, §10.6). That is decided (decision 42). The role's name and the mark's name
are mine and **[proposed]**, here and in the rest of §8. **[proposed]** The last three of the four act on the private
database only. On a hub with a declared database each is refused with `StoreNotOwned` (§8.11), and
`rotate-signing-key` works as before. `Roles.Database.Operator` on `identity-db` gives the group `identity-dba` what
that role gives on any database (§10.6). It holds no Sensitive action, because no predefined role of
`Cohesion.Database` does, and whether a database gets a schema approval and a restore, and who holds them, is an open
question in §15.

A consumer is another application. From the orders AppHost, abridged:

```csharp
var identityApp = app.Environment.Application("identity", localStandIn: Projects.BookStore_Identity_AppHost);
var identity = identityApp.IdentityHub.Get("identity");

var ordersApi = app.Web.Add<Projects.BookStore_Orders_Api>("orders-api", new()
{
    Settings = new()
    {
        ["Authentication:Authority"] = identity.Issuer,       // only the composite's outputs can be referenced
    },
});
```

- **The two tiers are two blocks of one declaration,** `Web = new() { ... }` and `Store = new() { ... }`. The hub has
  no size and no hatch of its own. `Lock`, `RoleAssignments` and `AllowBind` are on the hub, because access is to the
  resource and never to a tier. With a declared database the hub has one tier, and its `Store` block has one line.
- **Naming the database is the whole statement** **[proposed]**. `Store = new() { Database = identityDb }` takes
  what `app.Database.Add` returned and nothing else. A workload, or the database's connection secret, written in its
  place does not compile (CS0029). Any other member in the same `Store` block is refused on that line when the AppHost
  runs, because it would set nothing. The message, wrapped here, says where each member goes:

  ```text
  'identity': Store names the database 'identity-db', so this hub has no store tier, and Storage, Size, Durability,
  BufferPool and BackupBeforeUpgrade in the same Store block would set nothing. Storage, Size and BackupBeforeUpgrade
  belong on the database's own declaration: write them in the new() { ... } that declares 'identity-db'. A database
  declaration has no member for Durability and BufferPool: the program of 'identity-db' sets them. Remove them here.
  ```

  The store design document writes `Placement = StorePlacement.Shared` beside `Database`. Here naming the database
  alone says it: one fact written twice can disagree with itself.
- **What moved, and what has no member any more.** `Storage`, `Size`, `BackupBeforeUpgrade` and the hatch are members
  of a database declaration too, so BookStore's values moved to `identity-db` unchanged. `Durability` and `BufferPool`
  did not: a database declaration has no member for either. BookStore's `GroupCommit` and `256Mi` are in no AppHost
  any more. A Database program can set them: on main they are two options of the SQL engine, written in the callback
  of `AddSql` as `engine.Options.Durability = StorageCommitDurability.Grouped;` and
  `engine.Options.BufferPoolCapacity = 256L * 1024 * 1024;`. BookStore's program keeps to its one line (§8.3) and
  sets neither, so `identity-db` runs on the engine's defaults: `Synchronous`, which is one durable flush for each
  commit on a disk that supports one, and a buffer pool of 32 MiB for each database. **[Certain]** for the options
  and the defaults on main. Durability is not lower for it: both modes confirm a commit only once it is on disk.
  What changes is speed. Whether a database declaration should carry the two is an open question in §15.
- **Nothing checks that the named database holds identity's schema.** Any database fits the member: one whose
  program never calls the package compiles, emits and is admitted. The first thing that notices is the hub's own
  check at start (§8.8). The surface also accepts a database that another application declares, which is an open
  question in §15, and two hubs that name one database, which nothing in this document designs.
- **Nothing reports the opposite mistake either:** a database that was declared for the hub and that the hub's
  `Store` block does not name. The hub then gets a private database, the declared database runs with nothing
  reading it, and the hub's first deploy fixes that form (§8.2). **[proposed]** The run, `what-if` and a hub's first
  deploy say which form the hub takes, and that it cannot be changed afterwards. Whether admission should also
  refuse such a database is not settled and needs your word, because a hub of another application may be the one
  that names it.
- **The store block no longer places the store.** The node pool, the toleration and the storage class come from the
  environment's `stateful` class, and the requests from the size (§4.3). A tier that needs an exception has its own
  narrower hatch, which carries the per-tier T1 fields of the store role's allow-list (§7.3). From the invented
  `reports` application:

  ```csharp
  Store = new()
  {
      Storage = "20Gi",
      Size = Size.Large,
      WorkloadHatch = new() { Kubernetes = new() { StorageClass = fastStorage } },
  },
  ```

- **The placement pin has no spelling yet.** The builder surface let an AppHost pin the store tier to dedicated or
  embedded. The sections surface compiled no member for it: the store block has `Storage`, `Size`, `Durability`,
  `BufferPool`, `BackupBeforeUpgrade`, its hatch and, since 2026-11-22, `Database`, and nothing else (`SURFACE.md`
  §4.6). **[Certain]** `Database` is not a pin: it takes the hub out of the two private placements, and it cannot
  choose between them. Until a member exists, the environment's default decides (§8.2), and the acknowledgement that
  rule R4 asks for has nowhere to be written. This is an open point of the surface, not a decision.
- **Dependents see one resource,** `Cohesion.IdentityHub/identityHubs/identity`, with outputs `issuer` and
  `jwksUri`. An AppHost reads them as `identity.Issuer` and `identity.JwksUri`: an output is a typed property of the
  resource (decision 28) and keeps its camel-case name in the document. A tier cannot be referenced from an AppHost
  at all, because the resource has no member for one (CS1061). A `$ref` into a private child fails with the **same
  error as a path that does not exist**, so the child's existence is not revealed (§10.5).
- **A declared database is not hidden, and that is the difference a dependent can see.** `identity-db` is a resource
  with its own id, its own lock and role assignments, and a `connectionSecret` output. `cohesion get` lists it.
  Another resource of the identity application can read that output with no grant, because `bind` is asked for across
  applications only (§10.6), and another application can once `AllowBind` on the database names it. BookStore's
  `identity-db` has no `AllowBind`, so no other application can.
- **`cohesion get` hides owned children;** `--tree` shows them to a reader with `private/read`.
- **Operators read errors in three hops,** in a fixed order: a child's condition carries the driver's reason
  verbatim; the tier's condition quotes its first failing child; the composite's `Ready` quotes the first failing
  tier (§5.4). **[proposed]** With a declared database a fault of the data has a fourth place, which is another
  resource: the hub says `DependenciesReady=False` or `SchemaCurrent=False` and names the database. With
  `DependenciesReady=False` the reason is on `identity-db`, where a reader needs `Cohesion.Database/databases/read`
  and no `private/read`. With `SchemaCurrent=False` the database is Ready and says nothing about identity's schema:
  the reason, `DatabaseSchemaMismatch`, is on the hub's web tier, and the hub's `Ready` quotes it (§8.8).

### 8.6 Why the store's process settings are not in Program.cs

**Where this stands since 2026-11-22.** This subsection is row 8 of §15, which read "Where store-process settings
live". You did not approve it with the card "Approve seven, rewrite the store part", and it came back to you
narrower, as "Where the private database's settings live": it covers the private database and nothing else.
**Decided by you, 2026-11-22** (decision card, "In the AppHost, on the hub"; §1): "Durability, memory, size and disk
of the hidden database are written in the hub's Store block in the AppHost." The card gave a second sentence with
that answer: "A release of the hub's program never restarts the process that holds the data." That sentence is the
reason I gave you and no decision of yours, and it is too broad, which is my mistake: it does not hold in the
`embedded` placement, and in the `dedicated` one it holds only for a release that changes nothing but the hub's own
code. The paragraph "Where the argument holds" below says why. The argument that follows is the one I gave you
before the answer. Where the private database has a process of its own, it is the reason the private form is the
default. Its spellings, that the backup policy and the hatch are written in the same block, and that
`UseSqlDatabase(...)` stays for client-side behaviour, are mine and **[proposed]**. What a declared database does to
the argument is at the end.

You sketched `UseSqlDatabase(options => …)` as the place to configure the database. **I disagree, for the
store process, because** that process must not run consumer code and must not restart when Program.cs changes:
- **Program.cs is the web tier's code.** Anything the store process read from Program.cs would have to come from
  running the consumer's top-level statements, or from capturing the lambda at build time.
- **Running it** puts consumer code (and every package it pulls) in the process that holds the data and the store
  credential, and ties the store's image to every edit of Program.cs. Every web release would restart the
  single-writer store: a full outage, plus a backup.
- **Capturing it** works only for constants. Real lambdas read configuration
  (`store.BufferPool = config["Pool"]`). A generator would need a constants-only dialect of C#, its own diagnostics,
  and a second copy of the truth that drifts from the facade. Two of the four candidate designs tried exactly this,
  and both scored lowest on simplicity.

**What I'd do instead:** two facades, both owned by IdentityHub.
- `UseSqlDatabase(...)` in Program.cs for client-side behaviour, which only the web process reads.
- The `Store = new() { ... }` block of the AppHost's IdentityHub declaration for store-process settings, sizing and
  disk, which become spec. The store reads its settings from `COHESION_TIER_STORE_SETTING__*`, in both private
  placements, and from nowhere else.

**The risk in putting them in Program.cs** is store restarts on unrelated web releases, consumer code inside the
data process, and a C# dialect with rules nobody will remember. **The cost of my split** is that some people will
look for durability in Program.cs first. A compile-time error is not possible there, so the facade's XML docs and an
analyzer hint point to the `Store` block of the AppHost. **[Likely]**

**Where the argument holds, and where it does not.** The argument is about a store process, and only the `dedicated`
placement has one. In the `embedded` placement the private database is one more service in the hub's web process
(§8.1, point 3; rules R1 and R4 of §8.11). There the process that holds the data runs the hub's Program.cs, and
every release of the hub restarts it, wherever the settings are written. The `Store` block is still the place for
them in that placement, for another reason: the hub's program never chooses the placement. The type and the
environment settle it at the hub's first deploy: the allowed set is what both allow, and the environment's default
applies if it is allowed (§8.2). An AppHost may pin a placement inside that set once the surface has a member for
it, and it has none yet (§8.5). So one AppHost is deployed to environments that settle the placement differently,
and the settings have to be written where both placements read them. The card of 2026-11-22 said: "A release of the
hub's program never restarts the process that holds the data." That is false of `embedded`. Of `dedicated` it is
true of a release that changes only the hub's own code, and not of every release: one that raises the Cohesion
version, changes a setting or the storage class of the store, or puts back a store-tier field that a PATCH had
changed, gives the store a new revision and restarts it (§8.8; §8.13, point 1). The mistake is mine.

**What a declared database does to this argument.** Three things. The first and the third are mine and
**[proposed]**:

- **Its settings are in two places, and neither is the hub's Program.cs.** Storage, size, the backup policy and the
  hatch are on the database's own declaration in the AppHost, and become the spec of the Database resource.
  Durability and the buffer pool are set in the Database program, on its engine's options, because a database
  declaration has no member for them. The hub's `Store` block names the Database resource and nothing else (§8.5).
- **Consumer code runs in the process that holds identity's data.** The Database program is the developer's, as you
  decided on 2026-11-22, and the card named the cost: "so a program your developer wrote holds identity's data."
  (§1). It comes with every package it references and whatever else it registers. That is what the second point
  above argues against. With a declared database it happens by the developer's choice, for one application, in a
  project that says what it is. A team that declares nothing gets, wherever its environment gives the store a
  process of its own, a data process with none of its own code in it, and that is why the private database stays the
  default. In the `embedded` placement the hub's own program runs in the process that holds the data (the paragraph
  "Where the argument holds", above).
- **A release of the hub still does not restart the data process.** The Database program is another project and
  another image. It restarts when its own project changes, or when the Cohesion version of the package it calls
  does. So the other half of the argument holds for a declared database as it does for a private one in a process of
  its own: nothing in the web tier's Program.cs reaches the process that holds the data.

### 8.7 One declaration, three placements

The first drawing is the private database in its two placements, as before. The second is the third placement
**[proposed]**: a declared database.

```mermaid
flowchart TB
    subgraph local["local environment: one process, inprocess drivers, isolation none"]
        LRM["Embedded ResourceManager<br/>same SQL store as prod, under .cohesion/local"]
        subgraph lemb["store embedded, the local default"]
            LW1["Thread and AppEnvironmentScope identity.web<br/>Acme.Identity Main through the program bridge<br/>COHESION_TIER_STORE_PLACEMENT=embedded"]
            LS1["IdentityStoreService in the same scope<br/>SQL engine and server on an InMemory listener"]
            LD1[("directory .cohesion/local/acme/identity/store-data/engine")]
        end
        subgraph lded["store dedicated, the local-prodlike profile"]
            LS2["Child process identity.store<br/>generated tier program<br/>IdentityHubTiers.RunStoreAsync"]
            LW2["Thread identity.web"]
            LD2[("directory store-data/engine")]
        end
        LRM -->|"start entry"| LW1
        LW1 -->|"Sql.Client over InMemory"| LS1
        LS1 --- LD1
        LRM -.->|"store first"| LS2
        LW2 -->|"Sql.Client over loopback TLS<br/>generated CA, shared-secret auth"| LS2
        LS2 --- LD2
    end
    subgraph k8s["kubernetes environment prod, namespace acme-identity, store dedicated"]
        ING["Ingress and Service identity-web-https<br/>public host from the environment"]
        DEP["Deployment identity-web, 2 replicas<br/>image acme-identity, COHESION_TIER=web"]
        SVC["Service identity-store-sql, ClusterIP<br/>NetworkPolicy: only pods with the owner uid, tier web"]
        STS["StatefulSet identity-store, 1 replica, OnDelete<br/>image acme-identity-store: framework code only<br/>node pool stateful, toleration"]
        PVC[("PVC identity-store-data 20Gi<br/>ReadWriteOncePod, Retain")]
        SEC[("Secrets: store-credential, store-tls, signing-key")]
        ING --> DEP
        DEP -->|"Sql.Client over TCP and TLS<br/>COHESION_TIER_STORE_SQL_URL"| SVC
        SVC --> STS
        STS --- PVC
        DEP --- SEC
        STS --- SEC
    end
```

```mermaid
flowchart TB
    subgraph lsh["local environment, declared database: one process, inprocess drivers, isolation none"]
        LRM3["Embedded ResourceManager"]
        LDB["Thread identity-db, its own resource<br/>BookStore.Identity.Database Main through the program bridge<br/>AddSql main, AddIdentityHubDatabase"]
        LDD[("directory of identity-db under .cohesion/local")]
        LW3["Thread identity.web, the hub's only tier<br/>COHESION_TIER_STORE_PLACEMENT=shared"]
        LRM3 -.->|"database first"| LDB
        LRM3 -->|"start entry, once identity-db is Ready"| LW3
        LW3 -->|"Sql.Client over loopback<br/>the database's own credential"| LDB
        LDB --- LDD
    end
    subgraph ksh["kubernetes environment prod, namespace of application identity, declared database"]
        ING3["Ingress and Service identity-web-https<br/>public host from the environment"]
        DEP3["Deployment identity-web, 2 replicas<br/>image of the hub, the hub's only tier"]
        HSEC[("Secret of the hub: signing-key")]
        subgraph dbres["resource Cohesion.Database/databases/identity-db: its own lock, roles and outputs"]
            DSVC["Service for port sql 5432, ClusterIP"]
            DSTS["StatefulSet, 1 replica<br/>image of BookStore.Identity.Database: the developer's program<br/>node pool stateful, toleration"]
            DPVC[("PVC 20Gi, Retain")]
            DSEC[("connection secret, the output connectionSecret")]
        end
        ING3 --> DEP3
        DEP3 --- HSEC
        DEP3 -->|"Sql.Client over TCP and TLS<br/>COHESION_TIER_STORE_SQL_URL"| DSVC
        DEP3 -.->|"mounted through the reference"| DSEC
        DSVC --> DSTS
        DSTS --- DPVC
    end
```

| Tier need | Fabric child | inprocess | docker | kubernetes |
| --- | --- | --- | --- | --- |
| Store compute | Workload, `stateful`, 1 replica, Recreate | Thread (embedded) or child process (prodlike) | Container under the engine's init; the old one stops before the new one starts | StatefulSet with 1 replica |
| Store data | `Cohesion.Storage/volumes` | A directory | A named volume, with a mount directory owned by the container user | A PVC, `ReadWriteOncePod`, with `fsGroup` |
| Credential, TLS, signing key | Mount sources `generatedSecret`, `generatedCertificate`, one per (owner, name) | 0600 files | Files in a driver-owned volume | Secret volumes |
| Store SQL port | Endpoint with `visibility: owner` | Loopback, unadvertised | An internal network per composite | ClusterIP plus NetworkPolicy on the owner's uid |
| Web | Workload, endpoint, exposure `public` | Thread, 1 replica, loopback | Containers, host port | Deployment, Service, Ingress |
| Dedicated nodes | The environment's `stateful` class (§4.3); the tier's hatch for an exception (per-tier T1) | Not placed | Not placed | Node selector, tolerations |

StatefulSet, PVC, Secret and NetworkPolicy support are all new Kubernetes driver work; Docker needs volumes and
internal networks. **[Certain that none exists today]**

**[proposed]** The table is the private database's. With a declared database the hub's provider plans the `Web` row
and the signing key, and none of the store rows. Compute, data and the SQL port are then children of the Database
resource, planned by the Database provider from what its type predefines (§7.10): one stateful workload with one
instance, one `Retain` volume and the port `sql`, on the environment's `stateful` class. Two things in the table
have no counterpart there. The private tier's SQL port admits only the hub's own web pods. A database's port is what
its consumers connect to, so that guard cannot be the same, and this document does not design the network rule of a
declared database's port. On 2026-11-24 you said of it: "At the moment, it should be anyone.", for every resource,
and where a platform needs a default rule for ingress and egress, "just allow all. However keep a pin in it to
revisit later." (§1). So for now a declared database's port has no network rule, the credential check is its only
door, and the pin is an open question of §15. And the credential is the database's own, not a key generated per
composite (§8.10). One more gap is known since 2026-11-23, and it is in the second drawing and not in the table. The
drawing shows the hub connecting to the database's `sql` port over TLS, and as §8.3 writes the database's program
nothing opens that port or serves TLS on it (§15, open questions).

### 8.8 How the RM turns the spec into tiers, and orders them

```csharp
// resources/IdentityHub/Assimalign.Cohesion.IdentityHub.ResourceProvider. References fabric and libraries only.
public FabricPlan Plan(ResourceView view, FabricEnvironment environment)
{
    IdentityHubSpec spec = view.Spec<IdentityHubSpec>();
    var t = new TierPlan(view);       // children "<self>.<suffix>", owner = self, visibility private, uid labels
    StoreTierSpec s = spec.Tiers.Store;

    // The private database's volume. Reclaim Retain; engine root at <mount>/engine. Not planned for a declared database.
    VolumeRef StoreData() => t.Volume("store-data", s.Storage);
    SecretRef signing = t.GeneratedSecret("signing-key", SecretKind.EcdsaP256);   // platform secret, never in the RM store

    WorkloadBuilder web = t.Workload("web", spec.Artifacts.Web)
        .Tier(WebTier).Replicas(spec.Tiers.Web.Replicas)
        .Port(HttpsEndpoint, 8443).Probe(Probe.Http(HttpsEndpoint, "/.well-known/openid-configuration"))
        .Mount(signing, readOnly: true)
        .Resources(spec.Tiers.Web.Resources).Platforms(spec.Tiers.Web.Platforms);

    if (s.Database is FabricRef database)               // [proposed] shared: a database the application declares
    {
        // No store volume, workload, credential or artifact. The hub's provider creates nothing in the database and
        // composes no other provider: it reads one output through the reference, as any consumer of a database does.
        web.Setting(TierVariables.Placement(StoreTier), "shared")
           .DependsOn(database, output: "connectionSecret")   // waits for the database (§6.2); URL, credential, trust bundle
           .Gate(TierGate.SchemaCurrent(WebTier));            // each replica's own check at start; no DDL runs here
    }
    else if (s.Placement is TierPlacement.Embedded)     // allowed only where isolation is none, or pinned with acknowledgement
    {
        web.Stateful(Rollout.Recreate).Replicas(1).Mount(StoreDataMount, StoreData())
           .TierSettings(StoreTier, s.Options)          // COHESION_TIER_STORE_SETTING__*
           .Setting(TierVariables.Placement(StoreTier), "embedded")
           .Gate(TierGate.SchemaCurrent(StoreTier))
           .Backup(s.Upgrade.Backup, via: TierTask.Bridge(StoreTier, "backup"));
    }
    else
    {
        SecretRef key = t.GeneratedSecret("store-credential", SecretKind.Bytes(32));
        CertificateRef tls = t.GeneratedCertificate("store-tls", forEndpoint: "store-sql");
        WorkloadBuilder db = t.Workload("store", spec.Artifacts.Store)    // the tier artifact: framework code only
            .Tier(StoreTier).Stateful(Rollout.Recreate).Replicas(1)
            .Port(SqlEndpoint, 5740).Probe(Probe.Http(HealthEndpoint, "/ready"))   // 503 with the CS code while held
            .Mount(StoreDataMount, StoreData()).Mount(key).Mount(tls)
            .TierSettings(StoreTier, s.Options)
            .Gate(TierGate.SchemaCurrent(StoreTier))
            .Backup(s.Upgrade.Backup, via: TierTask.Run(spec.Artifacts.Store, "backup"))   // run by the outgoing artifact
            .Resources(s.Resources).Platforms(s.Platforms);
        EndpointRef sql = t.Endpoint("store-sql", db, SqlEndpoint, Visibility.Owner);
        web.Setting(TierVariables.Placement(StoreTier), "dedicated")
           .DependsOnTier(StoreTier, sql)                                 // COHESION_TIER_STORE_SQL_URL
           .Mount(key).Mount(tls.TrustBundle);
    }
    EndpointRef https = t.Endpoint("web-https", web, HttpsEndpoint, Visibility.Owner);
    t.Exposure("public", https, spec.Tiers.Web.Exposure);
    return t.Build();   // plus a revision per tier: store = fingerprint + settings + storage class
}
```

This listing was drawn before §7.10 and is left as it was, except for its first branch, which is of 2026-11-22 and
is described below. Two things in it predate the sections surface.
`.Resources(…)` and `.Platforms(…)` read a tier's requests and its platform block from the spec. With predefined
workloads each tier carries a class and a size, and the tier's hatch is applied last, as the sketch in §7.10 does. The
ports and the mount path are the second thing: the listing gives the web tier `HttpsEndpoint` 8443 and the store
`SqlEndpoint` 5740, and §8.10 mounts the store's data at `/var/lib/cohesion/store`, where the stubs' tier values are
`http` 8080, `sql` 5432 and `/var/lib/database` (§7.10). **[Certain]** that the two sets differ. Neither runs, and the
shared topology file of §8.2 must settle on one before phase 7.

A third thing predates the deploy rule of 2026-11-19. `s.Placement` reads the store's placement from spec. The
placement the RM decided is now a record in status (§8.2, decision 35), so `Plan` has to receive it with the view the
RM hands it, and a document that leaves placement out then plans the same store on every deploy. **[Guessing]** for
how: the view has no member for it in this document.

**The first branch plans a hub with a declared database** **[proposed]**. It reads `s.Database` from spec, and for
this branch spec is the right place: the document names the database on every deploy (§8.2). The plan is the web
tier and nothing of a store. `StoreData()` is not called, so no volume is planned, and no `store` workload, no
`store-credential`, no `store-tls` and no `spec.artifacts.store` exist. For the artifact that holds only if the
AppHost leaves the store's entry out of the document, which nothing says yet (§15, open questions). Two members are
new. `DependsOn(database, output: …)` says that the web workload reads one output of another resource: the RM
resolves the reference, mounts what the output carries and sets the same three tier variables that the dedicated
branch sets, which is why the hub's `Build()` needs no third branch (§8.4, §8.10). The gate is on the web tier,
because no store tier exists to carry it. **[Guessing]** for both member names.

Ordering inside the composite comes from one rule. A declared database is ordered by another one, at the end of this
subsection.
- An endpoint is Ready when its target workload is Available.
- A tier is Ready when its gated workload is Available **and** reports `SchemaCurrent=True` at the current revision.
- A workload that depends on a tier waits until that tier is Ready (`DependenciesReady`).

The same rule orders the first create, store upgrades, and rollbacks over a schema change that waits for approval. A
web-only release never touches a store that has a process of its own. In the `embedded` placement the web workload
is the process that holds the store, so every release of the hub restarts it, after a backup (rules R1 and R4,
§8.11). **[proposed]** One case touches a dedicated store too since 2026-11-19: a deploy also undoes every override
on the composite (§6.1). If someone patched a store-tier field, the next release changes the store's revision by
putting that field back, even when its code changed only the web tier. The undo is ordered and gated like any other
store change (§8.11).

The first PUT of a hub with a private database, here dedicated:

```mermaid
sequenceDiagram
    autonumber
    participant AH as AppHost or CLI
    participant RM as ResourceManager
    participant P as IdentityHub provider
    participant F as Fabric drivers
    participant S as identity.store
    participant W as identity.web
    AH->>RM: PUT applications/acme with identityHubs/identity, api-version 2026-12-01
    RM->>P: Validate, then Plan of type, spec and environment
    P-->>RM: placement dedicated from the environment default, 7 children, store before web
    RM->>RM: record the placement in status, never in spec
    RM-->>AH: 202 with operation op-41 and the plan
    RM->>F: reconcile volume store-data and the generated secrets
    F-->>RM: volume Bound, secrets present, values never in the RM store
    RM->>F: reconcile workload identity.store at revision s-1
    F->>S: start pod, COHESION_TIER=store, engine root at mount/engine
    S->>S: take root.lock, build engine, apply identity schema, open TLS listener
    RM->>F: reconcile endpoint identity.store-sql, visibility owner
    alt schema change waits for approval, CS03105 or CS03405
        S-->>RM: agent reports SchemaCurrent False with the CS code, readiness answers 503
        RM-->>AH: op-41 Blocked, web stays on its old revision or is not started
    else schema current
        S-->>RM: agent reports SchemaCurrent True at s-1
        S->>S: write the dataInitialized marker on the volume
        RM->>F: reconcile workload identity.web, tier store resolved
        F->>W: start 2 replicas with the SQL URL, credential and signing key mounted
        W->>S: TLS handshake, Startup frame with the shared key as evidence
        S-->>W: Ready frame
        W-->>RM: agent reports Available
        RM->>F: reconcile endpoint web-https and exposure public
        F-->>RM: public URL
        RM->>P: ReconcileAsync, children changed
        P-->>RM: Ready, outputs issuer and jwksUri
        RM-->>AH: op-41 Succeeded
    end
```

What the RM stores for the composite with a private database (children omitted):

```jsonc
{
  "id": "/environments/prod/applications/acme/providers/Cohesion.IdentityHub/identityHubs/identity",
  "uid": "0193b0c4-…", "type": "Cohesion.IdentityHub/identityHubs", "apiVersion": "2026-12-01",
  "metadata": { "generation": 4, "finalizers": ["Cohesion.IdentityHub"] },
  "spec": {
    "artifacts": {
      "web":   { "image": "registry.acme.example/acme-identity@sha256:9b1e…",
                 "contract": "Cohesion.IdentityHub/identityHubs@2026-12-01" },
      "store": { "image": "registry.acme.example/acme-identity-store@sha256:41ab…",
                 "fingerprint": "sha256:41ab…", "cohesion": "10.0.4", "formats": { "storage": 4, "sql": 39 } } },
    "tiers": {
      "web":   { "replicas": 2, "exposure": { "visibility": "public", "host": { "$parameter": "identityHost" } } },
      // no placement in spec: this document leaves it out, and what the RM decided is in status (§8.2)
      "store": { "options":   { "durability": "groupCommit", "bufferPool": "256Mi", "maxSessions": 64 },
                 "storage":   { "size": "20Gi", "class": "fast", "reclaim": "Retain" },
                 "resources": { "cpu": "1", "memory": "2Gi" },
                 "upgrade":   { "backup": "Required" },
                 "platforms": { "kubernetes": { "apiVersion": "2026-12-01",
                                                "nodeSelector": { "pool": { "$parameter": "statefulPool" } },
                                                "tolerations": [ { "key": "dedicated", "value": "stateful", "effect": "NoSchedule" } ] } } } }
  },
  "status": {
    "observedGeneration": 4, "provisioningState": "Succeeded",
    "conditions": [ { "type": "Ready", "status": "True" } ],
    "tiers": {
      "store": { "revision": "s-1", "dataInitialized": true, "transport": "tls-private",
                 "placement": { "value": "dedicated", "source": "environment", "decidedAt": "2026-12-01T14:02:13Z" },
                 "conditions": [ { "type": "Available", "status": "True" },
                                 { "type": "SchemaCurrent", "status": "True", "reason": "Applied", "message": "identity schema 7f3c" } ] },
      "web":   { "revision": "w-11", "conditions": [ { "type": "Available", "status": "True", "reason": "2/2" } ] } },
    "outputs": { "issuer": "https://id.acme.example", "jwksUri": "https://id.acme.example/.well-known/jwks.json" },
    "lastOperation": "/environments/prod/operations/op-41"
  }
}
```

`dataInitialized` is observed from the marker the store writes on the volume, so it survives a store rebuild of the
RM itself. **[Likely]** `placement` beside it is not an observation. The RM decided it once, at the first PUT (§8.2),
and keeps it in status because a deploy writes `spec` and never `status` (§6.1, decision 35).

Read this stored document with §7.10 in mind: it was drawn before predefined workloads, and I left it as it was, with
two corrections. The placement's source is now `environment`, here and in the sequence above, because the default
declaration shown first in §8.5, a hub that names no database, cannot pin a placement until the surface has a member
for it. The second correction is of 2026-11-19: the
placement moved from `spec.tiers.store` to `status.tiers.store.placement` (decision 35), here and in step 4 of the
sequence, and `metadata` no longer lists an owner per field (§6.1). What a GET adds to `metadata`, which is
`lastDeploy`, is in §4.2. What else that declaration would change:

- **Names.** The id would be under `applications/identity`, and the images would be BookStore's. `acme` and
  `acme-identity` are the names this example was drawn with.
- **The store tier's size and placement.** It would carry a size, `large` **[proposed]**, in place of `resources`,
  no `class` under `storage`, and no `platforms.kubernetes` block, because the environment's `stateful` class
  supplies the node pool, the toleration and the storage class. `statefulPool` is one of the five parameters that
  §4.3 removed.
- **The web tier's exposure.** It would name the `public` gateway of the networking application.
- **The form of a parameter.** This document writes `{ "$parameter": "identityHost" }`. The stubs write the same
  reference as `Cohesion.Environments/parameters/identityHost` **[proposed]** (§11.4). Which spelling a stored
  document carries is not settled. That it stays a reference is **[proposed]** (§7.4): spec and the last deployed
  document keep a parameter unresolved, as the spec above does, and never store the value it resolves to.

Artifacts, options, upgrade and status are unchanged, and they are the point of the example.

**A declared database is ordered by another rule, because it is another resource.** The ordering rule earlier in
this subsection promises a wait only for a tier inside one composite. Between two declared resources the order is
the rule of §6.2 (decision 47), which you decided on 2026-11-23 (decision card, "References set the order"; §1): "In
one application the RM creates or updates a resource once what it reads is Ready." The hub reads the database it
names, so the RM creates or updates the hub only once that database is Ready. Across two applications nothing waits,
as the same card said (§6.2). Until its database is Ready the hub reports `DependenciesReady=False`, a condition
that is mine and **[proposed]**. What follows in this paragraph and in the bullet under it is mine too, and
**[proposed]** as it was. The sequence diagram below draws BookStore's first deploy under the rule you decided. A
release of the hub alone never touches the database, and a change to the Database project alone restarts the
database and leaves the hub's revision as it is (§8.6). One case needs more than the rule:

- **A version update.** The developer raises the Cohesion version of both projects, usually one central number, and
  deploys once. The database goes first: its backup, if its declaration asks for one, then the new program, whose
  engine applies the difference. Then the hub rolls. While the database restarts, the old hub replicas have no
  database, so this is an outage of the hub, as a store upgrade of the private database is. For a short time old hub
  code also runs against the new schema. That is safe only if a release adds to the schema and removes nothing the
  previous release still reads, which is a rule for Cohesion's own hub authors and comes from the store design
  document. An old replica that restarts in that time must still pass the check at start, and the rule of the next
  paragraph is written so that it does.

**What the hub checks at start** **[proposed]**. With a declared database the schema and the code that reads it live
in two programs that are deployed at different times, and nothing at build time ties their versions together (§8.9).
So each hub replica checks, before it serves, that the database carries a schema it can serve against. The check is
the store design document's `CheckAsync`: one read of a one-row version table that the package's schema carries. A
replica that fails it does not serve. It reports `SchemaCurrent=False` with the reason `DatabaseSchemaMismatch`, its
readiness answers 503, and the hub's `Ready` quotes the reason and names the database. The check reads one row and
changes nothing: only the Database program applies a schema.

What passes is not an exact match. The engine's own check-only mode, `Verify`, demands one, and under it a replica of
the previous version that restarts while the database is already one version ahead would fail. So the version row
records two things: the schema's version, and the oldest hub version that can still run against that schema. A replica
passes when its own version is at or above that oldest version, and the schema is at or above what the replica needs.
The first half is the store design document's rule, where it is new and proposed, and the second half is mine. Three
cases end in the refusal. The database is older than the hub needs, because someone deployed the hub before the
database. The database is too new for this hub: its row names an oldest hub version above the replica's own. Or the
named database's program never called the package, which nothing checks earlier (§8.5). Whether the check is required
is not settled. In the store design document it is an open point: it records that you want the store's setup interface
to be optional, and whether that covers this check is unanswered. In the two private placements nothing changes, and
the store tier reports `SchemaCurrent` as before.

The first PUT of BookStore's identity application, which declares `identity-db` **[proposed]**:

```mermaid
sequenceDiagram
    autonumber
    participant AH as AppHost or CLI
    participant RM as ResourceManager
    participant P as IdentityHub provider
    participant F as Fabric drivers
    participant D as identity-db
    participant W as identity.web
    AH->>RM: PUT applications/identity with databases/identity-db and identityHubs/identity
    RM->>P: Validate, then Plan of type, spec and environment
    P-->>RM: placement shared because the spec names a database, web tier only, reads identity-db
    RM->>RM: record the placement in status with the source AppHost
    RM-->>AH: 202 with the operation and the plan
    RM->>F: reconcile identity-db first, its volume and its workload
    F->>D: start the program of BookStore.Identity.Database
    D->>D: Build, engine main creates database identity and applies the schema from the package, then listens
    Note over RM,W: until identity-db is Ready the hub reports DependenciesReady False
    D-->>RM: agent reports Available, identity-db is Ready with output connectionSecret
    RM->>F: reconcile workload identity.web, reference resolved
    F->>W: start 2 replicas with the database URL, its credential, its trust bundle and the signing key
    W->>D: TLS, authenticate with the credential of the database, read the schema version row
    alt the schema is one this hub can serve against
        W-->>RM: agent reports SchemaCurrent True and Available
        RM->>F: reconcile endpoint web-https and exposure public
        RM->>P: ReconcileAsync, children changed
        P-->>RM: Ready, outputs issuer and jwksUri
        RM-->>AH: operation Succeeded
    else it is not
        W-->>RM: agent reports SchemaCurrent False, reason DatabaseSchemaMismatch, readiness answers 503
        RM-->>AH: the hub is not Ready and its condition names identity-db
    end
```

The diagram draws the program of `identity-db` listening, and the hub reaching it over TLS with the database's
credential. As §8.3 writes that program it opens no SQL port, and what would make it serve TLS and check that
credential is not designed (§15, open questions).

What the RM stores for the same hub. Only what differs from the stored document above is shown:

```jsonc
"spec": {
  "artifacts": {
    "web": { "image": "…", "contract": "Cohesion.IdentityHub/identityHubs@2026-12-01" } },    // no store artifact
  "tiers": {
    "web":   { "replicas": 2 },
    // the reference is the whole store part: no options, storage, resources, upgrade or platforms beside it
    "store": { "database": { "$ref": "Cohesion.Database/databases/identity-db" } } } },
"status": {
  "conditions": [ { "type": "Ready", "status": "True" }, { "type": "DependenciesReady", "status": "True" } ],
  "tiers": {
    "store": { "dataInitialized": true,
               "placement": { "value": "shared", "source": "AppHost", "decidedAt": "2026-12-01T14:02:13Z" } },
    "web":   { "revision": "w-11",
               "conditions": [ { "type": "Available", "status": "True", "reason": "2/2" },
                               { "type": "SchemaCurrent", "status": "True" } ] } } }
```

All of it is **[proposed]**. `status.tiers.store` has no revision, no transport and no conditions, because no store
tier exists: it keeps the placement record and `dataInitialized`. The hub owns no volume on which a marker could be
written, so the RM sets `dataInitialized` itself, when the web tier first reports `SchemaCurrent=True` against the
database. From then on rule R2 holds the choice (§8.11). The size, the disk and the backup policy that the private
form keeps under `spec.tiers.store` are in the spec of `identity-db`, which is another stored document.

### 8.9 "Code-generate the database application": what is generated, and what is not

**Where this stands since 2026-11-23.** This subsection is row 9 of §15, which read "Framework-owned tier entries
run through SDK-generated programs". You did not approve it with the card "Approve seven, rewrite the store part",
and it came back to you narrower, as "Who builds the private database's program": it covers the private database and
nothing else. **Decided by you, 2026-11-23** (decision card, "SDK builds it at publish"; §1): "Publishing a hub also
builds a small program and a second image for its hidden database, with no application code in it. Cost: new SDK
build machinery and a rewritten rule on generated entry points." What follows is how I would build that. Its names,
its steps and its fingerprint are mine and **[proposed]**. The row's second question, which host the program runs,
you decided later that day: the hub's own small host, and not the Database area's (§1, the block on which host that
program is built on). This subsection is written for the hub's own, and its table keeps the other as the answer you
did not choose.

**Keep the outcome, for the private database in the `dedicated` placement:**
- the store tier is its own program and its own image;
- it is built automatically when the developer publishes;
- nobody writes a second project.

**With a declared database the third line is turned around.** The developer writes the second project, as you
decided on 2026-11-22 (§1): the Database program of §8.3, three lines of which one calls the package. The SDK
generates nothing for the database. That project is built and published as any Database project is, and the AppHost
names it on the database's own declaration (§8.5). What the hub's own project publishes then is not settled. As the
mechanism below is written it still builds the store's image, because the hub's project does not see what its
AppHost declares, and nothing uses that image. The AppHost's own `deploy` runs that publish (§11.1) and could leave
the tier out, which is not designed. This document said until 2026-11-23 that such a hub publishes one image, which
nothing below gives (§15, open questions). So the rest of this subsection describes the private database only.

**How:** Sdk.IdentityHub declares the tier entry, and the base SDK's `CohesionPublishTiers` target, which runs
after `Publish` or `PublishContainer`, does the rest:

```xml
<!-- sdks/Assimalign.Cohesion.Sdk.IdentityHub/Sdk/Sdk.props -->
<CohesionTierEntry Include="store"
                   Entry="Assimalign.Cohesion.IdentityHub.Hosting.IdentityHubTiers.RunStoreAsync"
                   Stateful="true" />
```

```csharp
// obj/<configuration>/cohesion/tiers/store/Program.cs, generated. Contains no consumer code.
return await global::Assimalign.Cohesion.IdentityHub.Hosting.IdentityHubTiers.RunStoreAsync(args);
```

1. Write a project beside it on the same `Sdk.IdentityHub/$(CohesionVersion)`, with no package references and
   `PublishAot` **inherited** from the outer project (NativeAOT cannot cross-compile between OSes, so a developer on
   macOS publishing `linux-x64` needs the framework-dependent path).
2. Restore and publish it with the outer RID and configuration.
3. Publish its container as `$(ContainerRepository)-store`, labelled with the contract, the fingerprint, and the
   storage and SQL formats.
4. Write `cohesion.artifacts.json`, which the AppHost folds into `spec.artifacts`.

- **The fingerprint** is the Cohesion version, the entry, the RID and the format labels. Not the .NET SDK version,
  so moving CI agents from SDK 10.0.300 to 10.0.301 does not restart every store. Identical for every application
  on one Cohesion version, so CI skips the build when the registry already has that tag. **[Likely]**
- **Endgame:** Cohesion publishes one stock store image per release and the SDK path becomes the air-gapped
  fallback. Nothing else changes, because the entry is the same. This is mine, **[proposed]**, and for a later
  version: on 2026-11-23 you chose the SDK build over "Cohesion ships one stock image", and the card did not ask
  about a later version.
- **What "built from your package" means here.** The generated program is the same as before 2026-11-22: it calls
  `IdentityHubTiers.RunStoreAsync`, which runs the hub's own small host, as you decided on 2026-11-23 (§1). The
  names are **[proposed]**, and so is my reading that only the schema comes from your package. What changed is
  inside that host: its `IdentityStoreService` calls `engine.AddIdentityHubDatabase(…)` where it used to build the
  schema itself (§8.4). So the private database does not run a Database program, and it is not built on the Database
  area's host (§8.1). The table below keeps the alternative you did not choose, the same program on that host.

**Drop the trigger and the content:**
- **Not from the call site.** A source generator cannot emit a second project, assembly or image. **[Certain]**
- **Not by capturing the lambda** (§8.6).
- **Not by copying user code** into the stateful, credential-holding process.
- **Not by generating database logic.** The logic is IdentityHub's, written once: the schema in the hub's database
  package, and the host around the engine in `IdentityHub.Hosting`. Generating it per application would make N copies
  that drift.

In short, for a private database in a process of its own: **generate the packaging, not the program.** What must
stay stable across web releases there is the store's identity, and a framework-owned entry with its settings
delivered as data is the only construction that gives that with no program of the developer's. A declared database
gives the same stability another way, with a program the developer writes and owns. An embedded private database is
a service in the hub's own program and restarts with it (§8.6).

| What could hold the hub's data | Verdict | Why |
| --- | --- | --- |
| A role of the consumer's own binary | Embedded and unmanaged only | Dedicated, it would restart the single-writer store on every web release, with consumer code in the data process |
| A generic stock Database host fed schema and options as data | Not as the v1 store | Needs schema-as-data, an image pipeline Cohesion lacks, and a ban on engine customization |
| A tier built from the consumer project with its sources removed | No | Drags the consumer's package graph and content into the tier build; the fingerprint stops being app-independent |
| **A generated two-line program over an area-owned entry** | **Yes: the private database.** That the SDK builds its program at publish, and that the program runs a host of the hub's own, you decided on 2026-11-23 (§1). That the program is this generated one, a single call into the hub's own entry, I showed you when I explained that option, before you chose it, so I count it as chosen with the option (§1). Its names are **[proposed]** | No consumer code, the schema compiled in from the hub's package, versions pinned by construction, stock image is a drop-in later |
| The same generated program, built on the Database area's host and not on the hub's own: the line a Database program has, with no consumer code | No. **Not chosen by you, 2026-11-23**: it was the second option of the card on the host (§1) | What this document weighed before you chose. **[Likely]**, except where a sentence carries its own tag. It would leave one host for the dedicated placement and for a declared database, so one readiness check, one `backup`, `export` and `import` and one way to present a credential to build and to test. **[Certain]** on `main` as of 2026-11-22: that host has its readiness check already and none of those three commands, and the hub's own host is not written at all. It would cost four things. First, `Database.Hosting` and its closure would be in the tier's image and, privately, in every framework that carries `IdentityHub.Hosting`. **[Certain]** on `main`: little of that closure is new. The App kernel already carries the module's configuration providers, `FileSystem.Physical`, `Hosting`, `Logging` and `DependencyInjection`, and the IdentityHub framework already lists `Web.Hosting` privately. It lists no `Web.Health` and no Database assembly today, and the Database private pair of §8.4 comes with either host. So what this host adds to that framework is two assemblies, `Database.Hosting` and `Web.Health`. Second, a whole Database application would run in a tier that must stay private. Where its program calls `DatabaseApplication.CreateBuilder(args)`, as a Database program does, it reads `appsettings` files from a content root, `COHESION_CONFIG__*` variables and the command line, in a tier whose settings come from `COHESION_TIER_STORE_SETTING__*` and from nowhere else (§8.6). **[Certain]** on `main`: a builder made with `new DatabaseApplicationBuilder(options)` starts with none of those sources. Third, the store's settings, which arrive as data, would have to be mapped onto that host. Fourth, the embedded placement and the ResourceManager run the engine inside another process, so they keep the small service either way. The private database would then be two things to build and to test, the small service where it is embedded and a Database application where it is dedicated, and the default embedded run would predict a dedicated one less than it does now (§8.13, point 4). Until 2026-11-23 this document counted a fifth, that host's HTTP health listener, under the words "its administration endpoint included". It is not a cost. **[Certain]** on `main`: the listener is created only where the program calls `AddHealthEndpoint`, or where the environment names a gateway and assigns a plain-HTTP endpoint named `http`, which then wins. It serves health, readiness and liveness routes, answers 403 for the rest of `/cohesion/v1`, and serves nothing else. And the store tier has a readiness port on either host (§8.8), which the hub's own host has to build. What your answer of 2026-11-22 made two is who owns the data: the hub, or a Database resource. That the two forms also run on two hosts was my recommendation when this row was written. Since 2026-11-23 it is your decision (§1, the block on which host that program is built on) |
| A child `Cohesion.Database/databases` resource that the hub's provider would create by itself | No | A private tier is a workload; this avoids provider-to-provider composition |
| **A `Cohesion.Database/databases` resource that the application declares, whose program calls the hub's package** | **Yes: the `shared` placement, when the application author chooses it (your direction of 2026-11-22)** | The hub's provider creates nothing and composes no provider: it reads one output through a reference. The schema reaches the database as code, through the package, not as data. Versions are not pinned by construction, because two projects restore their packages separately, so the hub checks at start (§8.8). The developer's code is in the data process (§8.6) |

The second row and the last row are different things. The second is a stock Database host that is fed a schema as
data, and it is still not how the first version holds the hub's data. The last is a Database program that the
developer writes, and the package hands it the schema as a compiled call.

### 8.10 How the tiers find and authenticate each other

| Variable | Store pod | Web, dedicated store | Web, embedded store | Web, declared database **[proposed]** | Status |
| --- | --- | --- | --- | --- | --- |
| `COHESION_PLATFORM` | `kubernetes` | `kubernetes` | `kubernetes` | `kubernetes` | New; replaces `COHESION_GATEWAY` |
| `COHESION_RESOURCE` | the composite's id | same | same | same | Exists; now holds the full id |
| `COHESION_TIER`, `COHESION_REVISION` | `store`, `s-1` | `web`, `w-11` | `web`, `w-11` | `web`, `w-11` | New |
| `COHESION_CONTROL_PLANE_ENDPOINT`, `COHESION_BOOTSTRAP_TOKEN_PATH`, `COHESION_TRUST_BUNDLE_PATH` | set | set | set | set | Exist; repurposed for the agent (§5.5) |
| `COHESION_ENDPOINT_SQL_{HOST,PORT,SCHEME}` | `0.0.0.0`, `5740`, `tcps` | not set | not set | not set | Exist |
| `COHESION_ENDPOINT_HTTPS_*`, `…_PUBLIC_URL` | not set | bind address, public URL | same | same | Exist; the public URL becomes the issuer |
| `COHESION_MOUNT_STORE_DATA_PATH` | `/var/lib/cohesion/store` | not set | same | not set: the hub has no data volume | Exists as a pattern; engine root is `<path>/engine` |
| `COHESION_TIER_STORE_SETTING__*` | store settings | not set | store settings | not set: the hub runs no store process | New; the only source of the private database's store-process settings |
| `COHESION_TIER_STORE_PLACEMENT` | not set | `dedicated` | `embedded` | `shared` | New; required when managed |
| `COHESION_TIER_STORE_SQL_URL` | not set | `tcps://identity-store-sql.acme-identity.svc:5740` | not set | the address of the database's `sql` port, from its `connectionSecret` output. Since 2026-11-24 that output is one connection string, and how this value comes out of it is not designed | New |
| `COHESION_TIER_STORE_CREDENTIAL_PATH`, `…_TLS_PATH`, `…_TRUST_BUNDLE_PATH` | verifier, cert and key | presenter, pinned cert | not set | the database's credential and its trust anchor, from the same output, with the same gap since 2026-11-24; no `…_TLS_PATH` | New |

- **The port and the mount path predate the stubs.** `5740` and `/var/lib/cohesion/store` are the values this table
  was drawn with. The stubs' store tier has `sql` 5432 and `/var/lib/database` (§7.10, and the note in §8.8).
- **Tier variables have their own namespace,** `COHESION_TIER_*`, so a tier named `store` never collides with an
  application resource named `store`. Dependents such as `orders-api` get
  `COHESION_DEPENDENCY_IDENTITY_HTTPS_URL` for the composite's public endpoint.
- **Credential.** One 32-byte key per composite is generated inside the platform and mounted into both tiers. The
  web tier sends it as Startup evidence over TLS, and `SharedSecretDatabaseAuthenticator` compares it in constant
  time for principal `identity-web`. This fits `DatabaseAuthenticator.AuthenticateCoreAsync(database, principal,
  evidence, ct)` unchanged. **[Certain]** A challenge-response is later hardening.
- **TLS** comes from a generated per-composite certificate, pinned through the trust-bundle file.
  `TlsConnectionLayer` already has client and server constructors. **[Certain that the layer exists; Likely the wiring]**
- **Plaintext** is never used off-box. Locally, the default embedded placement uses InMemory, and the prodlike
  profile uses loopback TLS with a generated CA.

**How a hub finds and trusts a declared database** **[proposed]**, but for the two decisions of 2026-11-23 that its
last two bullets name. The two bullets on the credential and on TLS describe the private database. A key and a
certificate that are generated per composite cannot span two resources, so a declared database works like this:

- **Finding it.** The hub's spec holds a reference to the database, `spec.tiers.store.database`. The RM resolves it
  when the document is admitted and writes a row in the reference index, as for any `$ref` (§6.2). The hub's
  provider reads one output through it, `connectionSecret`, and hands what it carries to the web tier under the
  three `COHESION_TIER_STORE_*` names that the dedicated placement uses. That is why the hub's program is the same
  in every placement: it sees a URL, a trust bundle and a credential path, and `shared` in place of `dedicated`.
  Since your answer of 2026-11-24 the secret holds the entire connection string (§1). How one string becomes these
  three values, or whether IdentityHub is handed the string whole, is not designed.
- **Authenticating.** The hub presents the credential of the Database resource, the one every consumer of that
  database reads. The values never enter the RM's store: the output carries a secret reference and its version, and
  the driver mounts the value (§6.2). When the database's `rotate-credentials` moves the version, the RM rolls the
  hub's web tier as it rolls any other reader.
- **Trusting it.** The hub pins the database's trust anchor, which arrives with the same output. What a connection
  secret holds you said on 2026-11-24: "The entire connection string." (§1). Its format is not written.
  **[Guessing]** that a trust anchor arrives with it.
- **Who else holds that credential.** Whoever may read the output. Inside the identity application that is any
  resource whose declaration reads `identityDb.ConnectionSecret`, with no grant asked. From another application it
  takes `AllowBind` on the database (§10.6). The SQL engine has no principals or grants of its own yet: a schema that
  declares one is refused at the engine's build. **[Certain]** for the engine. **[Likely]** for what follows from it:
  the credential is not narrowed to what a hub needs, and every reader of it can read and write identity's data. The
  private database has no such reader: its key is mounted into the hub's own two tiers and nowhere else.
- **Which database inside the engine.** The hub connects to the name its package fixes, as you decided on 2026-11-23
  (decision card, "The hub's package supplies it"; §1), and the Database program no longer writes that name. Its
  value, `identity`, is mine and **[proposed]**. One engine cannot hold the databases of two hubs under that one
  name, and telling a hub another name is not designed (§15, open questions).
- **A hub and a database in two applications** need the `bind` grant on the database and are ordered by the pipeline
  and not by the RM, as you decided on 2026-11-23 ("Across applications your pipeline orders them."; §1): nothing
  waits across applications. Until the database is Ready the hub reports `DependenciesReady=False`, a condition that
  is mine and **[proposed]** (§6.2, decision 47). The surface accepts the declaration. Whether the first version
  supports it is an open question in §15.

### 8.11 Rules that keep the stateful tier safe

| Rule | What it says | Why |
| --- | --- | --- |
| **R1** Single replica when embedded | An embedded store makes the web workload stateful: one replica, Recreate, holds the volume | One writer per engine root |
| **R2** Placement freezes | Once `dataInitialized`, placement cannot change. Moving between embedded and dedicated is a data migration (a future `migrate-placement` action), not a PATCH and not a deploy. A document that leaves placement out never moves a store, because the placement the RM decided is status (§8.2, decision 35). `PlacementImmutable` otherwise. Since 2026-11-22 the same holds between the private database and a declared one. **Decided by you, 2026-11-22** (decision card, "Yes, locked at first deploy"): "Once deployed, a hub cannot switch between the hidden and a declared database, even while empty or on a developer's machine. To switch, you delete the hub and deploy it again." **[proposed]** around it: the card's "Once deployed" is read as once `dataInitialized`, and a document that adds `Store.Database` to such a hub, removes it, or names another database is refused with `PlacementImmutable`. A future `migrate-placement` would have to move data between three placements, embedded, dedicated and a declared database. The first version ships no such move: between embedded and dedicated that is mine, and between the private database and a declared one it is the card's. Whether a later version gets one is open (§15) | Placement decides where data lives |
| **R3** A stateless web tier | The signing key is a generated platform secret; JWKS publishes the current and previous keys; `rotate-signing-key` replaces them. Device codes move into the store, written insert-if-absent. Until both land, web replicas above 1 fail with `PrimaryNotScalable` | Today the key is a file in `<contentRoot>/data`, which in a container is the writable layer: every restart mints a new key and invalidates every token. **[Certain]** |
| **R4** Embedded only where it is honest | Embedded is allowed where the environment's isolation is `none`, or when the AppHost pins it with an explicit acknowledgement. Then a backup through the program bridge gates every web revision | Embedded shares the web's release cycle, so every web release would otherwise be an unguarded store change |
| **R5** One writer, enforced | The engine takes a `root.lock` opened with `FileShare.None`. Kubernetes volumes are `ReadWriteOncePod`. NFS and SMB are unsupported for engine roots. Docker stops the old container before starting the new one | Today the SQL engine opens files with `FileShare.Read`, and on Linux a second writer can also open them; the Storage design says two engines over one root can start. **[Certain]** |
| **R6** Upgrades with a way back | The outgoing artifact runs `backup` before the store's revision changes. Every tier entry has `export` and `import`. When the format labels differ, the provider imports into a fresh volume. An older store artifact over newer data fails with `StoreDowngradeRefused` unless a restore is requested. `restore` and `rollback-store` are composite actions, and since 2026-11-21 both are marked Sensitive (§7.1). Each is refused unless the composite is held (below, decision 35) | The Database area's format fences say "recreate" (§0.4) |
| **R7** A waiting schema change is visible | A destructive change waits for approval (CS03105, or CS03405 on rollback). The store keeps serving the stored schema; only the new web waits. `approve-schema-change` is a Sensitive action whose record carries the schema hash, and the tier entry then allows that exact schema only. `Cohesion.IdentityHub Administrator` holds it by name, with `rotate-signing-key`, `restore` and `rollback-store` (§10.6). The record is status, which no deploy and no PATCH writes (below, decision 35) | `SqlSchemaBuilder` has the explicit opt-in. **[Certain]** |
| **R8** Orphans are never adopted by accident | A `Retain` volume survives its owner as an orphan row. A recreated composite adopts it only if `orphanedFrom` equals its own id and the type matches; otherwise `OrphanedChildExists`, naming `cohesion volume adopt` and `cohesion volume delete` | Avoids a wedged deploy or silent reuse of old data |

**Release gate.** Each Cohesion release must pass "export with N, import with N+1" for IdentityHub's store, the RM's
store and the Database area's own fixtures. **[Likely]** Since 2026-11-22 the hub's upgrade, backup and restore are
tested on two paths: once on the private database and once on a declared one. That is decided (by you, 2026-11-22,
decision 46: "Upgrade, backup and restore are tested on two paths."). **[proposed]** for what the second path can
test today. Its upgrade is the Database program's engine applying the package's new schema, and that can be tested.
Its backup and its restore are the Database resource's, and this document gives a database no `restore`. Until it
does, the second path tests the export and import by hand that stands in for one (§13; §15, the third point above
row 46).

**The rules with a declared database** **[proposed]**. The table above was written for the private database and
holds for it unchanged. A hub with a declared database has no stateful tier of its own. R1 and R4 do not apply to
it: its web workload holds no volume, and nothing is embedded. R3 applies unchanged, and it is what allows web
replicas above 1. R5 and R8 are the Database resource's own: its program runs the same SQL engine, which takes the
`root.lock`, and its volume is `Retain` and is adopted as R8 says. Three rules change:

| Rule | With a declared database (`shared`) |
| --- | --- |
| **R2** | Applies, as extended in the table above. The record is `shared`, and `dataInitialized` is set when the hub first serves against the database (§8.8). Pointing the hub at another database meets the same refusal, and so does renaming the database, because a rename is a removal and a new, empty database (§6.1). Those two refusals are mine: the card "Yes, locked at first deploy" speaks of a switch between the hidden and a declared database, and not of another database. So while a hub whose data is initialized names a database, no deploy takes that database away from it: a document that drops the database has to change the hub's `Store.Database` too, and that change is this refusal. A delete of the database through the API is refused with 409 `ResourceInUse`, as for any referenced resource (§6.2), and so is a deploy that drops a database which a hub of another application names (§6.1). The database goes only together with its hub, or before the hub's data is initialized (§8.13, point 10) |
| **R6** | Is not the hub's any more. The backup before an upgrade is `BackupBeforeUpgrade` on the database's declaration. The hub's `restore` and `rollback-store` are refused with `StoreNotOwned`, held or not, with a message that names the database. `StoreDowngradeRefused` has no subject: the hub's document names no store artifact |
| **R7** | The engine holds a destructive change in the same way, with the same codes, because it is the same engine. The hub's `approve-schema-change` is refused with `StoreNotOwned`. The approved hash is then a line of the Database program, in the callback of the package's extension (§8.3): code that a deploy carries, with no Sensitive action in front of it and no record in status |

So three things that the hub's Administrator can do for a private database have no counterpart that the RM guards
for a declared one. Point 9 of §8.13 says what that leaves. You decided on 2026-11-22 that the first version ships
so, and what stands in (decision card, "Yes, ship without it"; §1).

**The same rules under the deploy rule of 2026-11-19** (§6.1). The table was written before a deploy undid overrides.
Every rule in it still holds. What follows is what the rules need so that they keep holding. The points are about
a hub's private database. For a hub with a declared database the table above says what differs, and the point on
the hold has a sentence of its own. The points that cite
decision 35 or decision 38 state what you accepted on 2026-11-21, and the fourth point names what you decided with
decision 37. What rests on decision 36, and the parts of decision 37 that the card did not ask, are my proposal and
wait for your word.

- **Undoing an override passes the same gates** (decision 36). A deploy that undoes an override on a stateful tier is
  planned like any other change to that tier. Suppose someone with write on `identity` patches the store's buffer pool
  from 256Mi to 512Mi. That is a new store revision: the outgoing artifact runs `backup` first (R6), and the composite
  is down while the store restarts (§8.13). The next deploy of identity, whose code changed only the web tier, puts
  256Mi back, with a second backup and a second outage. No gate is skipped because the change is an undo, and a schema
  change that waits for approval (R7) stops an undo exactly as it stops a change from code. Before anything is sent,
  `what-if` prints the undo as a line under `Changes from code` with the cost `outage`, and nothing on the line says
  that it undoes a PATCH (§7.5). A type can mark a store-tier field as not patchable (§6.1, decision 38), and that
  mark is what keeps a UI away from the field in the first place.
- **An approval is a record in status** (decision 35). `approve-schema-change` leaves a record in the composite's
  status, `status.approvals.schemaChange`: the schema hash, who approved it, when, and the operation.

  ```jsonc
  "approvals": { "schemaChange": { "hash": "sha256:7f3c…", "by": "alice", "at": "2026-12-02T16:20:44Z",
                                   "operation": "/environments/prod/operations/op-44" } }
  ```

  The RM owns that record, and no deploy and no PATCH writes it. The store still receives the approved hash with its
  tier variables (§8.6), but the value comes from that record and never from `spec.tiers.store.options`.
  **[Guessing]** for how the provider reads the record. The reason is the rule itself. In spec the approval would be a
  field the document leaves out, so the next deploy would remove it: a deploy that lands between the approval and the
  store applying the schema would make the store wait for an approval again. Anyone with `write` could also approve by
  PATCH, around an action that is Sensitive.
- **The placement is a record in status too** (R2, decision 35). No deploy and no PATCH writes
  `status.tiers.store.placement` (§8.2), so a document that leaves placement out never moves a store, whatever the
  environment's default has become since.
- **A one-way field that a PATCH moved** (decision 37). You decided on 2026-11-19 what a deploy does when a PATCH grew
  a volume and the document still has the earlier size: the deploy passes, the applied value stays, and the resource
  and `what-if` flag the difference until the code says the same. The case you were asked about is the volume of
  `orders-db`, in §6.1. **[proposed]** for the rest, which you were not asked, and that includes the same answer for
  any other one-way field. A type marks its one-way fields, and for a stateful tier they are the volume's size and the
  store's artifact once its data is upgraded (R6). Placement is not one of them: no PATCH can move it, because a PATCH
  of a pin is refused with `PlacementImmutable` once `dataInitialized` (R2). An applied schema is not a spec field: it
  follows the store's artifact, and R7 guards it. Spec takes the document's value while the applied value stays. The
  flag is the condition `AppliedAheadOfCode` with the reason `OneWayField`, and `what-if` and the deploy's operation
  print `Cannot be undone`. So `StoreDowngradeRefused` never fails a deploy because of an earlier PATCH, and
  `PlacementImmutable` cannot, because no PATCH moves a placement. Both still refuse a document that itself asks to go
  below what is applied with no PATCH involved, such as a deploy of an older commit over upgraded data: that is the
  document's own content. A document that itself lowers a volume's size is refused in the same way, with
  `OneWayFieldLowered` (§6.1). After `rollback-store` or `restore` the applied artifact is the older one, so a
  document that names it asks for nothing that cannot be done and is admitted.
- **A hold stops the reconcile, not the deploy** (decision 35). Break-glass on a composite is a hold (§10.5), set by
  the action `pause` with an expiry. A deploy of identity while the composite is held stores the document's spec and
  reconciles nothing under it, so it does not rewrite a store that the holder is repairing by hand. **[proposed]** A
  hold on a hub with a declared database does not hold the database it names, which is another resource. A deploy
  during a hold on the hub alone updates that database, its schema included, under the held hub, so whoever freezes
  identity's data holds `identity-db` as well. The operation's step for the composite ends `Held`, which is not a
  failure. The gates above run when the hold is lifted and the
  reconcile resumes. Stopping the reconcile takes `pause`, which Incident Responder holds. Repairing a private child
  by hand also takes `private/read`, which Diagnostics Reader holds (§10.5). So a repair below a composite takes two
  predefined roles from the access file.
- **A stateful resource deleted through the API comes back under R8.** If the last deployed document declares it, the
  next deploy creates it again, with a new uid (§6.1). Its `Retain` volume is an orphan until then, and the new
  resource adopts it only as R8 says.
- **`restore` and `rollback-store` need a hold** (decision 35). Each is refused unless the composite is held. Both are
  Sensitive, so each takes the provider's Administrator role, `Cohesion.IdentityHub Administrator` here (§10.6).
  After either, the store runs an older artifact than `spec.artifacts.store` names, and the next reconcile would move
  it forward again. The hold keeps the reconciler away. `resume`, or the hold's expiry, reconciles to spec. So before
  the hold ends the code has to name the older artifact, or the upgrade runs again, and `what-if` says which under
  `Held` (§7.5). Neither action writes spec: what it leaves is on the platform (§7.1).

### 8.12 The ResourceManager uses the same mechanism

The mechanism the RM shares with a customer's hub is the private database's, and for the RM it is the only one.

- `builder.UseIdentityHub(...)` in the RM builds IdentityHub through `IdentityHubComposition`, and its store through
  the same `IdentityStoreService`. **[proposed]** Since 2026-11-22 that service declares the schema by calling the
  extension of the hub's database package (§8.4), so the RM's built-in hub is the package's third caller. The RM's
  own `rm` database uses the same pattern with its own entry.
- **The RM can never use a declared database, for itself or for its built-in IdentityHub.** An AppHost deploys
  through the RM, so a database that an AppHost declares exists only after the RM runs, and the RM needs its hub and
  its store before it can admit any document. The private form is the only form there.
- Two engines with two roots on one volume: `data/rm/engine` and `data/identity/engine`. The reason given here
  before 2026-11-22 no longer holds. It said that one shared engine would need a public seam typed with Database
  types. The package's extension is such a seam, it works on any SQL engine builder, and the RM could call it on the
  engine that holds `rm`. **[proposed]** The first version keeps two engines anyway. The one reason left is that
  the bootstrap of §9 is designed on them: two engine roots, `identity` applied before `rm`, and one export per
  database. Whether one engine would serve the RM better has not been weighed.
- **One listener.** IdentityHub's token, JWKS and discovery routes are mounted under the RM's endpoint through an
  internal Web-typed seam in `ResourceManager.Hosting`, behind the private pair. The system layer and
  `cohesion login` only ever need one endpoint.
- **Fixed placement:** embedded in v1. If the RM's store ever goes dedicated, the system layer deploys two workloads
  from `ResourceManagerTiers.RunStoreAsync`, and no RM code changes.
- **Serving mode uses `Verify`.** The RM never migrates its own schema while serving. Migration runs only in the
  system layer's `migrate` task, with `Apply` and inline migrations (§9.4).

### 8.13 The weaknesses of this design

1. **The stateful tier has no availability story.** One writer, no replication. Every change to the store's
   revision (a Cohesion upgrade, a store setting, the storage class) is an outage of the whole composite, made longer
   by the backup. Web scale-out also waits on R3. **[proposed]** Since 2026-11-19 a PATCH of a store-tier field costs
   that twice: once when it is made, and once when the next deploy undoes it (§8.11).
2. **Two release trains must agree.** The topology lives in the provider compiled into the RM; the tier entry and
   facade live in the consumer's images, at whatever IdentityHub version they restored. The contract label catches
   a mismatch at PUT, but the RM must keep serving every contract an image in the field can carry, and every area
   schema author must practise expand-then-contract with N/N-1 wire compatibility. **[proposed]** A declared database
   adds a third train, the developer's Database project (point 12).
3. **The second artifact is new SDK machinery with a long tail:** a nested restore of a generated project, a
   container per tier, fingerprint caching, several RIDs, air-gapped registries. The card named this cost in four
   words, "new SDK build machinery", and you accepted it on 2026-11-23 (§1). The list above is mine, and so is the
   rest of what the answer brings: a second image for each application, two items in `build-system.md` (§12.2) and a
   smoke consumer that publishes a tier artifact (§12.3).
4. **Local still predicts less than prod.** The default embedded run uses no TCP, TLS or tier artifact. The
   `local-prodlike` profile (§11.3) exists for this, and each area's CI must run it. You decided on 2026-11-23 that
   the dedicated placement runs on the hub's own host (§1, the block on which host that program is built on; §8.4).
   **[Likely]** On the Database area's host, which you did not choose, the default run would have predicted a
   dedicated one less (§8.9, the table's row on the Database area's host). The card named what the hub's own host
   costs, "a second host, with its own readiness check and backup", and you accepted it (§1): this host's readiness
   check and its backup are built and tested beside the Database area's.

The four points above are the private database's, and they stand. What "both" adds, all of it my reading of what
your cards on the hub's two forms cost: the four of 2026-11-22, from "Both, hidden by default" to "Yes, locked at
first deploy", and two of 2026-11-23: for point 8 the card "References set the order", and for point 13 the card
"The hub's package supplies it". It is **[proposed]** where it states a rule that no card decided:

5. **Two paths to build, test and document.** You accepted that on the card: "Upgrade, backup and restore are tested
   on two paths." Every release gate of §8.11 runs twice for the hub. Every store rule has two answers (§8.11), and so
   has every runbook: who restores identity's data depends on one line of an AppHost.
6. **No move between the two forms, and one way to switch.** You decided the lock on 2026-11-22 (decision card,
   "Yes, locked at first deploy"; §1): "Once deployed, a hub cannot switch between the hidden and a declared
   database, even while empty or on a developer's machine. To switch, you delete the hub and deploy it again." What
   follows is mine. Where a hub's data lives is fixed during the hub's first deploy, before any user exists (R2,
   §8.2). A team that starts on the private database and later wants to own the database cannot switch by declaring
   one: the deploy is refused with `PlacementImmutable`. The other direction is refused too. A hub that is deleted
   and deployed again is a new resource with a new uid, and in its new form it starts empty (§6.1). The old data
   stays behind, in the orphaned volume of the private database (R8) or in the declared database, and only an export
   and import by hand carries it across. Where other applications read the hub, the delete is refused while their
   references stand (409 `ResourceInUse`, §6.2), so each of them drops its reference first and declares it again
   afterwards. BookStore has four such applications. BookStore's hub also declares a lock, so a deploy that drops it
   takes an Owner (§10.6). What R8 answers when a hub comes back on a declared database while the orphaned volume of
   its old private database is still there is not written, and §15 asks it. The refusal holds on a developer's
   machine too, where the local store outlives a run (§11.3): whoever ran the hub with a private database and then
   declares one is refused locally. No CLI command deletes one resource. A local run is a deploy (§11.3), so a run
   without the hub's declaration deletes the local hub, and a later run declares it again in its other form. Whether
   that run gets past the orphan of the old store is the R8 question (§15). So what clears the refusal there for
   certain is deleting the directory `.cohesion/local/`. That loses the embedded RM's store, where the placement is
   recorded, and with it the local data of every resource. `PlacementImmutable` has no message yet that says what to
   do. BookStore's identity application made exactly that change in this revision. Whether a later version gets a
   move is an open question in §15.
7. **A declared database puts the developer's code in the process that holds identity's data.** You accepted that on
   the card "Developer writes it": "so a program your developer wrote holds identity's data." (§1). It happens by
   the developer's choice, and where the private database has a process of its own it is the reason that form is the
   default (§8.6).
8. **Two programs must be deployed in order.** Inside one application the RM orders them, by your answer of
   2026-11-23 (decision card, "References set the order"; §6.2, decision 47). You accepted its cost with it: "Cost:
   while a resource is not Ready, no change reaches its readers." For a hub that means that no release of the hub
   rolls out while its database is not Ready. Across two applications nobody does but the pipeline, and a hub
   deployed first does not serve (§8.8). Both forms have an outage at every change of the data process, and the
   declared form has one more thing that can change it: the developer's own Database project.
9. **The hub's three store actions have no subject.** `restore`, `rollback-store` and `approve-schema-change` are
   refused with `StoreNotOwned`. Backup, restore and schema approval are the Database resource's, and this document
   gives a database no `restore`, no `approve-schema-change` and no predefined role that holds a Sensitive action
   (§8.11). Until it does, a destructive schema change is approved by a line of code, and a restore of identity's
   data is not an action of the RM at all. You decided on 2026-11-22 that the first version ships so, and the card
   named what stands in: "a restore there is an export and import by hand, and a destructive schema change is
   approved in the database program." (decision card, "Yes, ship without it"; §1).
10. **Whoever may operate or delete databases at that scope can touch identity's database,** unless a lock and role
    assignments on it say otherwise. A private database is reachable only through the hub. A declared one is a
    resource of its own: a role given for every database of the environment reaches it, with whatever that role may
    do to a database, and every reader of its connection secret holds its one credential (§8.10). A delete reaches
    less than that. While a hub whose data is initialized names the database, a deploy that removes or renames it
    is refused with `PlacementImmutable`, and a delete through the API with 409 `ResourceInUse` (R2, §8.11). What
    those two refusals do not cover is the database going together with its hub, when one document drops both or
    the application is deleted, and the time before the hub's data is initialized. BookStore's `identity-db`
    carries `Lock = ResourceLock.CannotDelete` for those cases.
11. **Durability and buffer pool have no member on a database declaration.** For a private database they are two
    lines of the `Store` block, visible in the AppHost and in spec. For a declared database they are code in the
    Database program, which the RM does not see and `what-if` does not print (§8.5).
12. **Versions are no longer pinned by construction.** The hub and the Database project restore their packages
    separately. A check at start replaces the guarantee, and whether that check is required is itself open (§8.8).
13. **The program of a declared database does not show the name of the database that it holds.** You accepted that
    on the card "The hub's package supplies it": "Cost: the program does not show it." (§1). That the package fixes
    one name is your answer too: "The hub connects to the name its package fixes." What follows is mine. The name is
    then the same value in every application, so one engine cannot hold the databases of two hubs, and a database of
    the developer's own that already carries that name in the same engine makes the engine refuse the second
    declaration. Telling a hub another name is not designed, as the card's reason said (§8.3; §15, open questions).

---

## 9. Bootstrapping the ResourceManager: the system layer (risk 6)

### 9.1 The answer

You're right that something other than the RM has to deploy the RM. **I'd make it an ephemeral layer, not a
service that keeps running:**

- **What it is:** a `system` mode built into the RM program itself. It runs once per command, from an operator
  machine or CI, using the same build as the RM image. `cohesion system …` only forwards to it.
- **Where its state lives:** a small **system record** on the target platform, one revision per change, the way
  Helm keeps releases. The record lives **outside** the RM's store, so it survives losing the store.
- **How it touches the store:** every step that reads or writes the store (migrate, backup, export, restore) runs
  on the target as a **one-shot task** of the RM image, with the store volume mounted.
- **What the RM never manages:** its own process, volume, schema, trust material or version. There is no pivot.
  **[proposed]** For the same reason the RM never keeps its own data, or its built-in IdentityHub's, in a database
  that an AppHost declares: an AppHost deploys through the RM. Both are private databases in the RM's own process
  (§8.12).

Three facts drive this. **[Certain]** for each:
1. **The store runs on one node only.** Only one RM can run at a time, and an upgrade means stopping the only
   process that holds the state. A process cannot run that procedure on itself.
2. **The store can't always be carried forward in place.** The format fences in §0.4 mean the RM needs its own
   logical export, and it must run on the version that wrote the data.
3. **Applications keep running without their control plane** (platform rule 6), and both platforms can be
   re-adopted by observation (the GK5/GD5 hash on the platform's own objects). RM downtime during an upgrade does
   not take applications down, provided the agent never gates start (§5.5).

| | A. Ephemeral system mode (recommended) | B. Bootstrap and pivot, Cluster API style | C. Resident system agent |
| --- | --- | --- | --- |
| Upgrading a single-writer store | Something outside the RM stops it, backs it up, migrates, starts | The RM must stop itself; then nothing runs the remaining steps | The agent does it |
| The new version won't start | The outside process restores the old one | Nothing is left running. Manual repair | The agent restores it |
| The store is lost | The record survives; it is outside the store | The record was in the lost store | The agent's own state must survive too |
| Rights held at rest | Only the RM's own service account; install rights exist only while a command runs | Same as A | The agent holds install rights permanently (cluster-admin, or the Docker socket) |
| Who upgrades the layer | No one: the layer **is** the new binary | n/a | It needs its own installer, which is option A again |

- **B breaks exactly when you need it:** when a self-upgrade fails or the store is lost, the thing expected to
  repair the RM is the RM. kubeadm removed self-hosted control planes in 1.21 for this reason. **[Certain]**
- **C is a second control plane whose only job is the first one,** and something still has to install the agent.
  Its one real advantage, a custom resource for GitOps on Kubernetes, comes later as `system render`.
- **Why not the RM's own reconciler?** A reconciler converges many independent resources. Installing one RM is a
  fixed sequence with a destructive step in the middle (stop the only writer, then migrate). That needs a script
  with checkpoints. **[Likely]**

### 9.2 Shape

```mermaid
flowchart LR
    subgraph op["Operator machine or CI"]
        CLI["cohesion system verb<br/>thin, forwards"]
        SYS["RM program in system mode<br/>same build as the image"]
        KEY["~/.cohesion/environments/prod<br/>admin key, CA bundle, token cache"]
    end
    subgraph plat["Target platform"]
        subgraph sysns["System scope: cohesion-system"]
            REC[("System record<br/>revisions and lock")]
            SEC[("Platform secrets<br/>admin public keys, TLS, signing key")]
            RMW["RM workload, singleton<br/>Web routes, IdentityHub, Database<br/>private, in process, one version"]
            VOL[("Store volume<br/>rm and identity engines")]
            BAK[("Backup volume")]
            TASK["One-shot tasks of the RM image<br/>migrate, backup, export, import, restore"]
        end
        subgraph appns["One namespace or network per application"]
            W["Application workloads<br/>with the kernel agent"]
        end
    end
    CLI --> SYS
    SYS --> KEY
    SYS -->|"lock, record, scope, tasks, RM workload"| REC
    SYS --> SEC
    SYS --> TASK
    SYS --> RMW
    TASK --> VOL
    TASK --> BAK
    RMW --> VOL
    RMW -->|"reconciles"| W
    W -->|"agent reports"| RMW
```

### 9.3 System mode

```csharp
var builder = ResourceManagerApplication.CreateBuilder(args);
// args[0] == "system": CreateBuilder returns a system runner. It reads only the System(...) options and the
// composition descriptor (providers, apiVersions, platform, system options). Build() is never called, so no
// host service, IdentityHub endpoint or data directory is ever constructed on an operator's laptop.
```

- **Branch before Build.** Cohesion's `Build()` creates the provider and constructs every `IHostService`, and
  IdentityHub's builder creates its data directory and checks TLS in its constructor. A system mode that ran
  `Build()` would inherit those side effects and need secrets that exist only on the target. **[Certain mechanism]**
- **New hosting rule:** factories and constructors touch no files and validate no secrets. That work belongs in
  `StartAsync`. **[Likely]**
- **The platform contract** sits in the fabric root, and each platform implements it next to its drivers:

```csharp
namespace Assimalign.Cohesion.Fabric;

public interface IFabricSystemDriver
{
    ValueTask<SystemLease> AcquireAsync(SystemScope scope, string holder, TimeSpan ttl, CancellationToken ct);
    ValueTask<IReadOnlyList<SystemRecord>> ReadRecordsAsync(SystemScope scope, CancellationToken ct);
    ValueTask WriteRecordAsync(SystemLease lease, SystemRecord record, CancellationToken ct);          // fenced by lease generation
    ValueTask EnsureScopeAsync(SystemLease lease, SystemScopeSpec spec, CancellationToken ct);         // scope, RBAC, volumes, secrets
    ValueTask<SystemTaskResult> RunTaskAsync(SystemLease lease, SystemTaskSpec task, CancellationToken ct);   // deterministic name; adopts a running task
    ValueTask ApplyControlPlaneAsync(SystemLease lease, ControlPlaneSpec spec, CancellationToken ct);  // replicas 0 means stopped
    ValueTask<ControlPlaneObservation> ObserveControlPlaneAsync(SystemScope scope, CancellationToken ct);
}
```

```text
cohesion system install   --environment prod
cohesion system upgrade   --environment prod
cohesion system status    --environment prod          # reads the record and health; works with the RM down
cohesion system rollback  --environment prod --to 3 [--accept-data-loss]
cohesion system backup    --environment prod [--download <dir>]
cohesion system restore   --environment prod --backup <id>
cohesion system recover   --environment prod (--from-backup <id> | --rebuild) [--adopt]
cohesion system rotate    --environment prod (admin | tls | signing-key)
cohesion system uninstall --environment prod [--keep-store]
cohesion login            --environment prod          # admin key → RM token, cached
```

### 9.4 The system record and the lock

```jsonc
// Kubernetes: Secret cohesion-system/cohesion-system.v4, type cohesion.assimalign.com/system-record
{ "type": "Cohesion.System/installation", "apiVersion": "2026-12-01",
  "environment": "prod", "platform": "kubernetes", "revision": 4,
  "state": "deployed",                  // pending-install | pending-upgrade | deployed | superseded | failed | recovering
  "release": { "version": "10.1.0", "image": "ghcr.io/assimalign/resource-manager-kubernetes@sha256:9c1e…",
               "composition": "sha256:41ab…",                       // providers, apiVersions, platform, system options
               "agentProtocol": { "min": 1, "max": 2 } },           // running agents are not upgraded with the RM
  "store": { "formats": { "storage": 4, "sql": 39 },
             "databases": { "rm": { "schemaHash": "sha256:77d0…", "dataMigration": "2026-12-01.003" },
                            "identity": { "schemaHash": "sha256:0b12…" } } },
  "trust": { "endpoint": "https://rm.acme.internal",
             "secrets": { "admins": "cohesion-rm-admins", "signingKey": "cohesion-rm-signing", "tls": "acme-rm-tls" },
             "admins": [ { "client": "system:admin", "kid": "kM3v…", "enabled": true } ] },
  "backups": [ { "id": "r3-20261118T100211Z", "kind": ["physical", "export"], "release": "10.0.4", "sha256": "e5f1…" } ],
  "operation": null }                   // while pending: ordered steps with status, so a rerun resumes
```

- **The operator's machine keeps only credentials:** the admin private key, the CA bundle and the token cache.
  Everything a second operator or CI needs is on the target. That avoids Aspire's deploy state living on one
  developer's machine. **[Certain that Aspire caches deploy state locally]**
- **The lock is separate from the record:** a Kubernetes Lease, a Docker lock container, or a local file lock. It
  expires unless renewed. If a laptop sleeps mid-upgrade, it loses the lock, and running `upgrade` again resumes
  from the steps saved in `operation`. That avoids Helm's stuck `pending-upgrade`.
- **Docker renews by delete-and-recreate.** Docker cannot update a container's labels, so the holder renews by
  deleting the lock container by id and recreating it by name; a 409 means the lock was lost. Every record write
  carries the lease generation. **[Likely]**
- **Tasks have deterministic names** (`migrate-r4`). A resumed run adopts the task that is still running instead of
  starting a second writer on the same volume.
- **The image must match the binary.** Before anything else, the command runs `system version` as a task from
  `release.image` and compares its composition hash with the local program's. A 10.1 laptop never installs a 10.0
  image.

### 9.5 Install

```mermaid
sequenceDiagram
    autonumber
    actor Op as Operator or CI
    participant Sys as RM program, system mode
    participant Plat as Platform API
    participant Task as One-shot task, RM image
    participant RM as RM, serve mode
    Op->>Sys: cohesion system install --environment prod
    Sys->>Sys: read System options and composition, no Build
    Sys->>Plat: acquire system lock with TTL
    Sys->>Plat: read system records
    alt a record exists
        Sys-->>Op: refuse AlreadyInstalled, use upgrade or recover
    end
    Sys->>Plat: ensure scope, RBAC, admission guard, volumes
    Sys->>Plat: write record r1, pending-install
    Sys->>Task: system version from the release image
    Task-->>Sys: composition hash, must equal the local one
    Sys->>Sys: mint admin key pair, private key stays on the operator machine
    Sys->>Plat: ensure secrets, admin public key, signing key, TLS and CA unless supplied
    Sys->>Task: migrate-r1 with the store volume mounted
    Task->>Task: create engine roots, apply identity then rm schema inline
    Task-->>Sys: exit 0 and schema hashes
    Sys->>Plat: apply RM singleton with image digest, mounts, restart policy
    RM->>RM: open store in Verify mode, load signing key, start routes and reconcilers
    loop until Ready or timeout
        Sys->>RM: GET /system/health
    end
    Sys->>RM: client_credentials token with a JWT signed by the admin key, at /identity
    Sys->>RM: create environment prod, platform and policy
    Sys->>Plat: write record r1 deployed, release lock
    Sys-->>Op: endpoint, CA bundle path, credential path
```

**[proposed]** When install creates the environment, the RM stores the environment document that install was given as
that environment's last deployed document, its first. `environment apply` replaces it from then on, as a deploy
replaces an application's (§6.1).

### 9.6 Upgrade, including the store and the private tiers

- **Skew.** One minor version at a time; patches freely. The binary running the upgrade is the target version. The
  RM keeps accepting the previous agent protocol (N-1), so running applications never need a redeploy because the
  RM moved.
- **The private tiers upgrade with the binary,** in one `migrate` task: check the formats, apply `identity`, apply
  `rm`, run recorded data migrations, then convert stored specs to each type's current storage apiVersion. Keys and
  certificates live in platform secrets and are not touched. **[proposed]** Since 2026-11-22 `identity` is declared
  by the hub's database package (§8.12). The step, its order and the two engine roots are as before.
- **The last deployed documents are converted in the same step** **[proposed]** (§5.3, §6.1). The RM keeps one per
  application, as emitted (decided by you on 2026-11-21, the first sentence of decision 36), and **[proposed]** one
  for the environment (decision 39), each at the apiVersions the AppHost wrote. An override is a difference between a
  resource's spec and that document, so whoever compares the two has to read both at one apiVersion. `migrate`
  therefore converts each stored document together with the specs. If the specs moved and the documents did not, a
  comparison would show overrides after an RM upgrade that nobody made. And once a release retires an apiVersion, a
  document that still carried it could not be read at all, so `migrate` converts it then at the latest. The conversion
  changes versions only, and it never changes an effective value. References stay unresolved. Where the newer
  apiVersion gives a field another default than the apiVersion the document was emitted at, `migrate` writes the older
  default into the converted spec and into the converted document alike. Both sides get it, so it is no override, and
  it is the one place where a default is ever written. The new default first applies when a deploy sends a document
  emitted at the new apiVersion that still leaves the field out, and `what-if` lists that under `Changes from the
  environment or the type`. `hash` stays the hash of the document as it was emitted, so a pipeline can still tell
  which build's document is deployed. `GET …/document` returns the stored document, which after a conversion is at the
  newer apiVersions, with `convertedFrom`, the apiVersions it was emitted at, and `convertedAt` (§5.2).
- **Removing an apiVersion is checked twice before anything is written:** online from the in-use counts `GET /system`
  reports, and offline at the start of `migrate`. **[proposed]** Both checks count the last deployed documents with
  the stored specs.
- **Roles change with the binary** (§10.6, decisions 42 and 43). A predefined role may change with an RM upgrade,
  when a provider adds a type or marks an action, and a custom role follows its base. After the upgrade the RM emits
  `RoleExpanded` for every role, predefined or custom, whose resolved rights grew, and `RoleNarrowed` for a loss. A
  name in a custom role that the new build would check differently than the admission that let it in is suspended
  with `RolePermissionSuspended`, and it grants nothing until the next deploy or `access apply` checks the role
  again. What it costs: a custom role changes without its author acting, and an event is the only notice. The event
  names are mine and **[proposed]**.
- **A format change is not a migration.** The old image exports; the new image imports into a fresh volume.
  **[proposed]** The export, which the diagram below calls spec-only, then has to carry what the deploy rule keeps
  beside spec, or the import loses it: the last deployed documents, holds, labels, the origin of each authorization
  entry, the role definitions with their origins (§10.6), and the two records the RM keeps in status (the store
  tier's placement of §8.2 and an approval of §8.11). It need not carry the operation of a PATCH: since 2026-11-22
  no list reads one (§5.3).

```mermaid
sequenceDiagram
    autonumber
    actor Op as Operator or CI
    participant New as RM vN+1, system mode
    participant Plat as Platform API
    participant Old as RM vN, serving
    participant TOld as Task, image vN
    participant TNew as Task, image vN+1
    participant RMN as RM vN+1, serving
    Op->>New: cohesion system upgrade --environment prod
    New->>Plat: acquire lock, read record r3 deployed vN
    New->>TNew: system version, composition hash check
    New->>Old: GET /system, apiVersions in use
    New->>New: preflight, skew, apiVersion removals, schema plan, format change
    New->>Plat: write record r4 pending-upgrade with resumable steps
    New->>Old: POST /system/maintenance on, best effort
    New->>Plat: stop RM vN and wait until gone, the hard fence
    New->>TOld: backup-r4, physical copy and spec-only export
    TOld-->>New: backup id and hashes, added to record r4
    alt formats change
        New->>TNew: import-r4 from the export into a fresh store volume
    else same formats
        New->>TNew: migrate-r4 inline
    end
    TNew-->>New: exit code and applied schema hashes
    New->>Plat: apply RM vN+1 in maintenance, reconcilers paused
    loop health gate
        New->>RMN: GET /system/health
    end
    alt healthy
        New->>RMN: POST /system/maintenance off
        New->>Plat: record r4 deployed, r3 superseded, release lock
    else unhealthy or timed out
        New->>Plat: stop RM vN+1
        New->>TOld: restore the physical copy
        New->>Plat: apply RM vN from record r3
        New->>Plat: record r4 failed, r3 deployed, release lock
    end
```

Two details make the automatic rollback lossless: backup and export run on the **old** image, the only version that
can read its own data accurately; and the new RM starts in maintenance, accepting no writes until the health gate
passes. **[Likely]**

### 9.7 Rollback, recovery, and what the RM may do about itself

- **Before commit:** rollback is automatic, as above. No data lost.
- **After commit:** `system rollback --to 3` restores the backup taken at r4, replays spec-only documents whose
  `generation` moved since (exported by the newer binary at an apiVersion r3 understands), and discards later
  operations and status, which are rebuilt by observation. Anything inexpressible needs `--accept-data-loss`. **My
  default advice is to roll forward**, because the schema only goes forward.
- **What a restore and a rollback do to overrides** **[proposed]** (§6.1, decision 36). Spec and the last deployed
  documents are in one store (§5.3). A backup holds them together, and restoring one restores both together: every
  override that existed at the backup exists again, and what was deployed or patched after the backup is gone from
  desired state. The next deploy of an application undoes its restored overrides, as any deploy does. `system
  rollback` is harder, because it replays specs over an older backup. Its export has to carry what the export of §9.6
  carries, for the same reason. With each spec that moved comes the last deployed document of that application, so
  that an override is still a difference from the right document, and with it what observation cannot rebuild: a hold,
  labels, the origin of an authorization entry, a role definition, the store tier's placement and an approval. The
  operations made since r4 are the exception, and they are still discarded. An override made since r4 therefore keeps
  its value, and the operation log no longer says who made it. Since 2026-11-22 nothing else is lost with those
  operations, because no list takes an author from them (§5.3).
- **A failed deploy is not rolled back** **[proposed]** (§6.1, decision 36). The automatic rollback above belongs to
  the system layer and to the RM's own upgrade. An application's deploy has none. Admission is all or nothing, so an
  admitted deploy has already undone every override in desired state, whatever its rollout does afterwards, and the
  RM never puts the earlier spec back by itself. Going back to earlier code is another deploy, of the earlier commit.
  Putting an override back is a new PATCH, and nothing has kept the value the override had: whoever sends it has to
  know the value.
- **Rule for recovery:** anything that cannot be regenerated never lives only in the store. Admin keys, TLS, the CA,
  signing keys and every provider-generated credential live in platform secrets labelled with the resource uid.
  Desired state is reproducible from the AppHost documents in source. What was made through the API and is in no
  document is the exception, and the deploy rule makes that exception larger **[proposed]**: overrides, holds, labels
  and API-made authorization entries live only in the store. The first row of the table below lists them.
- **After restoring an older backup, the RM never deletes newer workloads it doesn't know.** It starts in recovery
  mode (reconcilers paused, garbage collection off), rebuilds status by observing the platform, and reports orphans
  for an operator to decide. Cluster API's warning that "move is not backup and restore" applies. **[Certain]**

| Lost | Survives | Gone unless backed up |
| --- | --- | --- |
| The store | Record, secrets, workloads, agent credentials | Operation history, events, runtime principals. **[proposed]** Overrides, which are the spec PATCHes not in source; the last deployed documents; holds; labels; API-made authorization entries (locks, role assignments, bind grants, denies); approvals and the store tier's recorded placement |
| Store and system scope | Workloads in application scopes | All of the above, plus the signing key: every agent needs a new credential |
| The whole platform | Off-platform copies (`system backup --download`) and source | Everything on the platform |

**What the first row costs under the deploy rule** **[proposed]**. A lost override costs what the next deploy would
have cost anyway: deploying from source gives exactly the state that deploy would have given (§6.1). The last
deployed documents come back with the first deploy of each application. The rest does not come back from source. A
lock an Owner set in the UI, a grant given to an incident team and a hold are gone until someone makes them again. So
a protection that must survive the loss of the store belongs in code or in the access file, or else the store's
backups are all that protect it. The store tier's placement can be read back from the platform, because the workload
that mounts the store's volume says which placement runs. **[Guessing]** for that last sentence: nothing designs it
yet.

| The RM **may** | The RM **may not** |
| --- | --- |
| Serve a read-only `GET /system`; `PUT` returns 405 `ManagedBySystemLayer` | Deploy, scale, re-image or restart itself |
| Export its own store online on a schedule, each database in one Snapshot-isolation transaction (identity first, then rm, with an import that tolerates dangling references) | Migrate its own schema or formats outside a system task. While serving it opens the store in `Verify` mode and refuses a mismatch: `StoreSchemaMismatch: record r4 expects rm sha256:77d0…, run cohesion system upgrade` |
| Manage its private tiers' runtime data: principals, assignments, environments | Create, rotate or delete its trust material |
| Enter maintenance when the system layer asks (writes get 503 with `Retry-After`) | Touch the system scope. Drivers refuse it; on Kubernetes a `ValidatingAdmissionPolicy` blocks the RM's account there **[Likely]** |

### 9.8 Per platform

| | inprocess (local) | docker | kubernetes |
| --- | --- | --- | --- |
| Who starts the RM | The AppHost process. **No system layer** | System mode creates `cohesion-rm`, `restart: unless-stopped`, under the engine's init | System mode applies StatefulSet `cohesion-rm`, `replicas: 1`, `updateStrategy: OnDelete` |
| System scope | `.cohesion/local/` | Network `cohesion-system` | Namespace `cohesion-system` |
| Store volume | A directory | Volume `cohesion-rm-store` | PVC, `ReadWriteOncePod` |
| Record | `.cohesion/local/system.json` | Volume `cohesion-system`, read and written by tasks | One Secret per revision |
| Lock | File lock | Lock container, renewed by delete-and-recreate | Lease `cohesion-system` |
| One-shot task | Direct call | `run --rm`, deterministic name | Job, deterministic name, `ttlSecondsAfterFinished` |
| Secrets | 0600 files | Files in the `cohesion-system` volume, mounted read-only | Secrets, mounted |
| RM's platform access | n/a | The Docker socket: root on the host | A ServiceAccount, a ClusterRole over application namespaces, impersonation of application ServiceAccounts for T3, an admission policy guarding `cohesion-system` |
| Single-writer guarantee | One process plus `root.lock` | Unique name, system lock, `root.lock` | StatefulSet of 1, `ReadWriteOncePod`, system lock, `root.lock` |

### 9.9 Authentication bootstrap

**The first admin is a key pair, created before any RM process exists.** IdentityHub starts up already trusting
it. **[Likely]**
1. `install` generates a P-256 key pair on the operator's machine. The private key goes to
   `~/.cohesion/environments/prod/admin.jwk` (0600, DPAPI on Windows); the public key goes into the
   `cohesion-rm-admins` secret and the record.
2. The RM registers a code-first IdentityHub client `system:admin` from the mounted keys. RM authorization treats it
   as Owner at the root scope.
3. `cohesion login --environment prod` signs a JWT and presents it in a `client_credentials` request
   (`private_key_jwt`, RFC 7523), then caches the token.
4. On day 2 the admin creates real principals, grants roles, and **disables** `system:admin`. `system rotate admin`
   re-enables or replaces it, and needs platform write access.

- **The first Sensitive action is handed out with `escalate`** (§10.6, decision 44). No wildcard matches a Sensitive
  action, so on day 2 nobody holds one to pass on, an Owner included. The first assignment of Incident Responder or
  of a provider's Administrator is therefore an `access apply --escalate` by an Owner of the environment, and each
  use of the flag is recorded on its operation. The names are mine and **[proposed]**. What they do is decided.
- **Missing today:** IdentityHub supports only `ClientSecret`. **[Certain]** v1 needs `private_key_jwt` and a
  signing key loaded from a mounted secret. Until then: a generated client secret, shown once.
- **The real root of trust is access to the platform.** Whoever can write `cohesion-system`, or the Docker socket,
  controls the RM, as kubeadm's `admin.conf` does. The design says so rather than pretending to defend against it.
- **TLS:** bring your own certificate, or let system mode create a private CA whose certificate goes into the record
  and into `~/.cohesion/environments/prod/ca.pem`. Agents receive it through `COHESION_TRUST_BUNDLE_PATH`.

### 9.10 Who builds the RM image (decision 6)

The Docker and Kubernetes drivers live in cohesion-platforms, which pins a cohesion build. An RM image built in
`cohesion` cannot contain them without a cycle between the repositories. **[Certain]**

**Recommendation:** one stock RM image per platform, built in cohesion-platforms from `Sdk.ResourceManager`, the
Cohesion providers and that platform's driver package. An operator who needs a different provider set builds their
own RM program from the same SDK, and the upgrade preflight's composition and apiVersion checks are its safety net.
**[Likely]** Since decision 18, "the Cohesion providers" means one per area, and an RM can reconcile only the types
it was built with. The stock image carries all of them: eighteen, or more if Rezolvr and VpnGateway are not among
today's eighteen areas, which was not checked (§12.4).

---

## 10. Grouping and permission scopes (risk 9)

### 10.1 The answer

**Recommended: B2.** Groups nest up to a fixed depth inside an environment, as GCP folders do. A group is a
*location property* of an application and never appears in a resource ID, so adding groups later changes no ID.
**Ship it first at depth 0**, where it behaves exactly like a resource group per application (environment >
application > resource), and turn on groups later with no migration.

Two uncomfortable facts:
- **[Certain] IdentityHub has no directory today,** and production human login is not implemented. Outside Local,
  RBAC v1 covers service principals only until federation or user flows land.
- **[Certain] On Kubernetes every instance shares the `cohesion-instance` ServiceAccount** with every verb on
  Leases. Per-resource identities (§5.5) fix that, and are worth doing before RBAC.

### 10.2 The parts that are the same in every option

- **Identity versus address** (§4.1). Everything that points at a resource stores its `uid`. Delete and recreate at
  the same path gives a new `uid`, so grants placed directly on the old resource do not transfer. That is the secure
  default, and grants declared in code come back with the document.
- **Three relations, kept apart** (Crossplane's and Kubernetes' lesson):

| Relation | Means | Cardinality | Who can hold it |
| --- | --- | --- | --- |
| Containment (`parent`) | Where it sits; permissions inherit along it | Exactly one parent | Environment, group, application, composite |
| Ownership (`owner`) | Who deletes it | One owner, inside the same application | Application, composite |
| Views (`labels`) | Browsing, cost, dashboards | Many | Anything; never inherits, never grants |

- **The environment is a hard boundary.** It binds the platform; nothing moves across it; one RM serves one
  environment, so groups belong to one environment.
- **Platform objects never take identity from the hierarchy.** Drivers label every object with the `uid`, adopt
  by `uid`, and name objects from a placement name assigned at first reconcile and never recomputed. A group is
  never a namespace: moving a group would mean redeploying it, and renaming a StatefulSet loses its claims.

### 10.3 The options

**A. Fixed: environment > application > resource.** The application is the group.
- Scopes: environment, application, resource. The application is scope, lifecycle owner and name space at once.
- A team with 10 applications needs 10 assignments, or one grant that is too broad at the environment. It needs a
  creator-owner rule, or CI needs environment-wide access administration.
- Verdict: correct and cheap, but nothing sits between the environment and the application.

**B. Bounded nested groups with inheritance** (management groups, GCP folders). At most 3 levels under the
environment. An application sits in exactly one group or at the root. Groups contain but never own, and cannot be
deleted while not empty. The question is whether the hierarchy goes into the ID:

```
B1, path-encoded (Azure style)
/environments/prod/groups/commerce/groups/orders-team/applications/orders/providers/Cohesion.Database/databases/orders-db

B2, location as metadata (GCP style)
/environments/prod/groups/orders-team                                         flat group id, spec.parent = commerce
/environments/prod/applications/orders/providers/Cohesion.Database/databases/orders-db     identical to option A
"metadata.location": ["commerce", "orders-team"]
```

**C. Flat containment plus label-selector scopes.** IDs never change; you relabel instead of moving. But **every
label write becomes a grant**: anyone who may write a resource can relabel it into another team's scope, or out from
under a deny. Closing that needs governed label values with their own permissions, which is a hierarchy rebuilt with
worse ergonomics. Right only for non-inheriting views, and later as a narrow-only condition on an assignment.

| | A fixed | B1 nested, in the path | **B2 nested, metadata** | C flat plus selectors |
| --- | --- | --- | --- | --- |
| Resource ID | v1 shape | Long, encodes groups | **v1 shape** | v1 shape |
| A group or app move changes IDs | No groups | The whole subtree | **Never** | No moves |
| Delegated admin per team | No | Yes | **Yes** | Only with governed labels |
| Where escalation can happen | Assignments | Assignments | **Assignments** | Assignments and every label write |
| Store cost | Parent pointers | Bulk path rewrites and aliases | **Parent pointers and a small closure table** | Label index and a selector engine |
| Explainability | High | High | **High** | Low |

**Why B2 over B1:** B1 repeats the path-equals-identity mistake at the worst possible point, the move that should be
cheapest. Azure resource moves change IDs and break direct references; GCP folders move without touching project
IDs. **[Certain for both platforms' documented behaviour]**

### 10.4 B2, shipped at depth 0 first

```mermaid
flowchart TB
    env["Environment prod<br/>/environments/prod<br/>root scope, platform kubernetes"]
    subgraph tree["Group tree: location metadata, not in IDs, depth up to 3"]
        gc["Group commerce"]
        go["Group orders-team<br/>parent commerce"]
        gp["Group platform"]
    end
    subgraph orders["Application orders, group orders-team"]
        api["Cohesion.Web/applications/orders-api"]
        db["Cohesion.Database/databases/orders-db<br/>lock CannotDelete"]
    end
    subgraph identity["Application identity, group platform"]
        hub["Cohesion.IdentityHub/identityHubs/identity<br/>composite"]
        subgraph priv["Private children, contained and owned by the composite"]
            store["workloads/identity.store"]
            web["workloads/identity.web"]
        end
    end
    env --> gc --> go --> orders
    env --> gp --> identity
    hub --> store
    hub --> web
    api -.->|"ref across applications<br/>needs identityHubs/bind"| hub
    api -.->|"ref"| db
    ra1(["assignment at orders-team<br/>orders-oncall: Operator"]) --- go
    ra2(["assignment at prod<br/>platform-admins: Owner"]) --- env
    dn1(["deny at prod, Deny Administrator<br/>everyone except the break-glass principal: */delete"]) --- env
    dn2(["system deny at the composite<br/>write, delete, actions, bind, move"]) --- priv
```

Two things in the diagram changed on 2026-11-18. `orders-api` is a `Cohesion.Web/applications` resource
**[proposed]**; it has a private workload child like the composite's, which the diagram does not draw. The
assignment at `orders-team` is the predefined `Operator` role of decision 29, which you accepted on 2026-11-21,
where it was the Workloads area's operator role (§10.6).

### 10.5 Private children are private by structure

Before 2026-11-18 only a composite had private children. Now every physical resource has them (§7.10): the workload
that runs `orders-api` is a private child of `Cohesion.Web/applications/orders-api`, and the volume of `orders-db` is
a private child of the database. The rules below now cover them. That revision changed none of them; the last two, the
rule called Locked and break-glass, were revised on 2026-11-19. The one workload that is not private is a low-level
one, declared through `app.Workloads`.

Two consequences, which the builder surface did not have. **[Likely]** for both:

- **A Contributor or a Reader on the orders application no longer reads the workload that runs `orders-api`.** They
  read the web application, whose status names its child's fault by role (§5.4). Only Owner and Diagnostics Reader
  see the child. That is why the operations role had to move (§10.6).
- **A fabric or a virtual resource that acts on a program names the physical resource, never its child.** An
  exposure's `Target`, an egress rule's `From` and a network policy's `AppliesTo` are references to
  `Cohesion.Web/applications/orders-api`. The driver needs the selector of the child's platform objects, so the
  physical resource must re-export it in its own `status.outputs.platform`. v2 did not need that rule, and it is not
  written anywhere else yet.

- **Contained and owned by the composite,** always in the composite's application (Crossplane v2: children live in
  the composite's scope).
- **Hidden.** Lists skip them unless `?$expand=children`. Reading one needs `{type}/read` **and**
  `Cohesion.Resources/private/read`, held only by Owner and the predefined role Diagnostics Reader. Anyone else gets
  404. It is a guarded name: no wildcard matches it, and no custom role holds it, named or through its base (§10.6).
- **Unreferenceable from outside.** Only the composite and its own children may target a private child. A ref from
  anywhere else fails with **exactly** the error of a nonexistent path. A child's outputs leave the composite only as
  outputs the composite re-exports.
- **Locked.** Each composite owns one system deny over everything below it: `*/write`, `*/delete`, `*/actions/*`,
  `*/bind`, `*/move`. A wildcard in a deny matches everything, Sensitive actions and the narrower rights of §10.6
  included, so the deny also refuses `settings/write` and a part below the composite. The reconciler is not a
  principal and is unaffected. A write below that deny answers 404 to a caller without `private/read`, and 409
  `OwnedByComposite` only to a caller who may see the child (§7.1, decision 35). The deny is the RM's own entry, with
  the origin `system` (§10.6).
- **Break-glass is a hold, and the hold carries a time-boxed exception** (§6.1, decision 35, which you accepted on
  2026-11-21). The hold stops the reconcile, so that it does not restore what the holder is fixing. The exception
  lets the holder write below the deny above: while a composite is held, the holder may write its private children,
  and the exception ends with the hold. The holder is the principal that invoked `pause`, the `by` of
  `metadata.hold`. The roles design of 2026-11-21 narrowed the exception, and that changes decision 35. The
  exception is checked on every request, and it holds only while the caller is the holder, still holds `pause` on
  the resource, and holds `Cohesion.Resources/private/read` there. For such a holder it carries read, write and the
  children's own actions below the held resource, such as a restart: a holder who may rewrite a child and may not
  restart it cannot finish a repair. A holder without `private/read` only stops the reconcile. The reason is that a
  custom role may name `pause` (§10.6). If the hold alone opened the private children, such a role would open what
  no custom role may hold. What it costs: a repair below a composite takes two predefined roles from the access
  file, Incident Responder and Diagnostics Reader. **[proposed]** for two details that the row of decision 35 does
  not state. The rest of the deny stays, and the exception carries no `delete`, no `bind` and no `move`. And what
  the holder writes on a child is the one thing that is rolled out under a hold: the child's own driver applies it,
  and nothing else reaches the child until the hold ends. There is no separate exception entry to write or to
  forget. This text says composite because that is where break-glass is needed. Every resource carries
  `metadata.hold` (§4.2), so any resource may be held: on a physical resource the hold covers its private children
  in the same way, and on a fabric or a virtual resource, which has none, it only stops the reconcile. Until
  2026-11-19 the pause was a field of the composite's spec. Under your rule of that day a field the document leaves
  out goes back to its default at the next deploy, so a routine deploy would have ended the pause while the holder
  was still working on a child. The pause is therefore not a field of spec. It is a hold on the resource,
  `metadata.hold` (§4.2): who, why and until when. A deploy writes `spec`. It never writes `metadata.hold`,
  `metadata.labels` or `status`.
  - **Who sets and lifts it.** Only the action `pause` sets a hold, and only the action `resume` or the hold's expiry
    lifts it: `cohesion invoke <id> pause --until <time> --reason <text>` and `cohesion invoke <id> resume`. An expiry
    is required, and a `pause` without one is refused. No deploy and no PATCH writes a hold. Each action needs its own
    permission, `{type}/actions/pause` or `{type}/actions/resume`, and `{type}/write` is not enough. Both are
    Sensitive actions. A provider marks an action Sensitive in the catalog (§7.1), no wildcard role holds one, and a
    role has to name it (§10.6). Incident Responder holds `pause` and `resume` on every type, and the access file of
    the environment says who holds that role. A custom role may name `pause` too, but an AppHost gives its own
    on-call `pause` only through a deploy whose sender holds `pause`, or that an Owner of the environment sends with
    `--escalate`, and by default no pipeline holds `pause`. So a pipeline that holds Application Deployer can deploy
    to a held resource and cannot lift the hold. **[proposed]** `resume` may also be invoked by whoever holds `pause`
    on the resource: the row of decision 35 does not say so. **[proposed]** `pause` on a resource that is already
    held replaces the hold with no reconcile in between: it sets a new `until` and `reason`, and its caller becomes
    the holder and takes over the exception, if it holds `private/read`. Anyone who holds `pause` on the resource may
    do it, with one case ruled out in the fine print of §10.6: a `pause` by a caller without `private/read` is
    refused while the current holder has the exception.
    Whether a holder may renew a hold before each expiry, and whether any holder of `pause` may replace another
    holder's hold, are open questions of §15. Each `pause` has its own operation, so the earlier holder and expiry
    stay on record. The environment's policy says how long a hold may last, and where it says nothing the limit is
    24 hours.
  - **What a deploy does to a held composite.** It stores the document's spec, so code stays the source of truth, and
    it reconciles nothing under the held resource: not the composite, and not its private children. The operation's
    step for that resource ends `Held`, naming who holds it and until when, and that is not a failure. `generation`
    moves, `observedGeneration` stays behind, and `metadata.hold` says why. The other resources of the application are
    reconciled as usual. A PATCH of a held resource is stored and waits exactly as a deploy's spec does. So a hold
    freezes what runs. A change that was applied before the hold keeps running until the hold ends, through every
    deploy in between, and a PATCH made during the hold does not take effect until the hold ends: the order decides.
    The deploy's operation ends `Succeeded` (§5.4), and `cohesion deploy` prints the hold, who set it and until when,
    and exits 0. **[proposed]** A reconcile that an output change or an environment change would send to a held reader
    waits too, and the operation that changed the output names its held readers, by application and count. A grace
    period does not wait for a hold: `rotate-credentials` revokes the old credential when its grace ends (§6.2), and
    its answer names the held readers that still use it. A schema change that waits for approval is not a hold: its
    operation is `Blocked`, not `Held` (§8.8, §8.11).
  - **What `what-if` prints.** `Held` first, before any change: who, why and until when.
  - **Keeping an emergency change through deploys.** Send the PATCH, wait until it is applied (`observedGeneration`
    equals `generation`), then `pause`. From then on no deploy rolls anything out on that resource, so the change
    keeps running until `resume` or the expiry. The code has to carry the change by then, or the reconcile that
    follows undoes it. `pause` first and PATCH second does nothing until the hold ends. This is the way I recommend
    for a change that must outlast the next deploy, and it is the only one this design has. Its price is that a held
    resource takes no rollout at all, a new image included. It also takes two rights: Operator may send the PATCH of
    an operable key and does not hold `pause`, so the hold takes Incident Responder or a role that names `pause`.
  - **How it ends.** Reconcile resumes at `resume` or at the expiry and then applies the stored spec, a PATCH made
    during the hold included. That plans the children again, so what the holder wrote on a child lasts until then and
    no longer, and a private child still never carries an override (§7.1). A fix that must last goes into the code. An
    expiry needs nobody: the rollout of everything stored during the hold then starts unattended, at the time
    `--until` named. That rollout has an operation of its own, the one `resume` returns or one that the RM opens at
    the expiry. An expiry that falls while `restore` or `rollback-store` runs waits until that action ends.
  - **Two actions need a hold.** `restore` and `rollback-store` are refused unless the composite is held (§8.11).
    Both are Sensitive, and the provider's Administrator holds them (§10.6). **[proposed]** Both act on a hub's
    private database. On a hub whose declaration names a database they are refused with `StoreNotOwned`, held or
    not, as `approve-schema-change` is: the hub does not own that store, and restoring it is a matter for the
    Database resource, for which this document names no `restore` (§8, decision 46; §15, open questions).
  - **A child that stays stuck.** An audited `abandon-child` action removes a stuck child's finalizer and lists the
    platform objects it orphaned.
  - **The precedent, and its limit.** Cluster API's pause flag is the precedent for one thing: a pause that stops
    reconcile. **[Certain]** It is no precedent for the rest. That the pause is kept outside spec, that it must
    expire, and what a deploy does to a held resource are this design's own. You accepted them with decision 35.

### 10.6 The permission model

**Actions come from provider code.** Every type gets `read`, `write`, `delete`, `bind` (another application may
consume it through `$ref`) and `move`, plus the provider's own `actions/{name}`. Since 2026-11-21 a type also gets
`settings/write` and one permission for each part its provider declares (below). `Cohesion.Authorization` has six
named rights beside the reads and writes of its entry types: `roleDefinitions/read`, `roleDefinitions/write`,
`denyAssignments/write`, `locks/delete`, `escalate` and `delegate`. The environment has `environments/whatIf`. This
document writes those seven by their short names: `escalate` is `Cohesion.Authorization/escalate`. Providers are
compiled in, so the catalog is closed per RM build, and a generator turns it into an action bit set that is AOT-safe
and allocation-free. The generator also emits the table from a permission's name to its bit, the table from a spec
path to its part, the operable keys each provider lists, and `Permissions.<Area>` for the AppHost. A role resolves by
lookup when it is admitted, with no reflection.

Decisions 35, 38, 41, 43 and 44, which this section states, read the last deployed document. Keeping that document is
the first sentence of decision 36, and you decided it on the evening of 2026-11-21 ("Yes keep one document.", §1), so
the five no longer wait for it. On 2026-11-22 you decided that the RM says nothing about a later deploy undoing a
change made through the API and lists no such change, and the rest of decision 36 stays **[proposed]** (§0, points 13
and 22).

**Permissions narrower than write (decided by you, 2026-11-21, decision 41).** Until that day a type had one `write`,
a PATCH of any field needed it, and no operations role held it. Every spec field may be patched unless its type marks
it (§6.1), so a role that let on-call change a setting would also have let it change what runs. `write` therefore
gets three narrower rights beside it, each closed by default. The names in this block are mine and **[proposed]**.
What they do is decided.

- **What stays.** `{type}/write` stays whole. A deploy needs it on each resource it changes, and so does a PATCH of a
  field that none of the three rights below covers. Whoever holds `{type}/write` may change every part and every
  setting of that type. Owner, Contributor (the predefined role or a provider's own Contributor) and the Application
  Deployer hold it. Operator and a provider's Operator do not.
- **Operable settings.** `{type}/settings/write` admits a PATCH of `spec.settings` at keys that are marked operable,
  and at no other key. Operable is for a setting what `Operate` is for an action (below): the word of whoever listed
  it that on-call may use it. Two places may list a key:
  - the type's provider, for the settings its own features register. The Web area has that notion today, a
    registered setting such as `cors` (§6.1). **[Certain]** The provider writes
    `[assembly: OperableSetting("Cohesion.Web/applications", "Cors:*")]` (§7.1);
  - the resource's declaration in the AppHost, for the application's own keys: `OperableSettings = ["Checkout:*"]`.
    The document carries the list as `spec.operableSettings`. Its type marks that field as not patchable, and the
    check reads the list of the last deployed document, as `scale` reads the range.

  Four rules hold for every operable key.
  1. A pattern is an exact key, or whole segments followed by `:*`. A bare `*` is refused.
  2. Each type reserves the sections its own host reads, such as `Authentication`. Only the provider lists a key
     there.
  3. The value is a literal. A setting whose value is a reference (an output, a parameter, a secret), in the last
     deployed document or in the stored spec, is wiring, and wiring takes `{type}/write`.
  4. Where an application has no last deployed document, the permission admits nothing.

  To compare keys, case does not count and `__` is `:`, as the program reads them. Operable says who may change a
  key, and live says how the change is delivered (§6.1): an operable key that is not live restarts the workload, and
  the answer to the PATCH says so. A low-level workload, declared through `app.Workloads`, has no operable settings in
  the first version: what a setting does there depends on an image the RM knows nothing about. What a declaration's
  list costs: no role's definition changes, and yet a deploy of orders that lists a new key lets everyone who holds
  Operator on that resource change it, the platform's on-call included. Orders cannot narrow the role in return. The
  platform team can, with a deny of `settings/write`, and a deny has the scope of the environment or a group, so it
  reaches every application of that group. The answer you did not choose lets only the provider list keys. An
  application's own keys, such as `Checkout:*`, would then always take `{type}/write`, and on-call could not touch
  them at night.
- **Parts.** A provider may assign other spec fields to a named part, and each part is a permission:
  `[assembly: ResourcePart("Cohesion.Database/databases", "storage", Paths = ["spec.storage"])]` gives
  `Cohesion.Database/databases/storage/write`. A field in no part takes `{type}/write`, so a forgotten mark stays
  closed. The names `settings`, `actions`, `read`, `write`, `delete`, `bind` and `move` are refused as part names, and
  a part's paths are read from the newest apiVersion the RM serves.
- **Actions that write spec say where.** `ResourceAction` gains `PatchesSpec`, a list of paths, and `Operate` (§7.1).
  `scale` lists one path, the minimum of the declared range (§6.1), so it works without `{type}/write` and can write
  nothing else. It is checked against the range of the last deployed document, so a range that a PATCH widened does
  not widen what the action may do. `Operate = true` puts an action into the Operator roles, unless it is Sensitive.
  Sensitive is the word for an action that no wildcard grants and that a role must name (§7.1). So what Operator may
  invoke comes from the catalog.

**How a PATCH is checked,** in this order (decision 41):

1. The caller may read the resource. If not, the answer is 404 or 403 as before, and nothing below is revealed.
2. A field its type marks as not patchable is refused with `FieldNotPatchable`.
3. A lock that denies write refuses the change, and so does a composite's system deny, the holder of a hold excepted
   (§10.5). A deny of `{type}/write` refuses every change of spec, by whatever right. A deny of a narrower permission
   (`settings/write`, a part, an action) refuses only a request that relies on it, so it stops neither a deploy nor a
   caller who holds `{type}/write`.
4. A PATCH that the RM sends for an action passes when the caller holds `{type}/actions/{name}` and every changed
   path is one of that action's `PatchesSpec` paths.
5. A PATCH that a caller sends passes with `{type}/write`. Any other caller needs, for every changed path, the part
   that covers it, and for a settings key the four rules above.
6. One uncovered path refuses the whole PATCH with 403 `PathNotPermitted`, which names each path and the permission
   it needs. Nothing is stored.

The rule for a one-way field stays. A PATCH of `storage` by the part's holder is admitted and carries the notice
`CannotBeUndone` (§6.1): the next deploy keeps the grown size and flags it, which is decision 37. A change through
any other part, and a change of an operable setting, is an override, and the next deploy undoes it.

**What the narrower rights cost.** No resource manager I know checks a PATCH key by key inside one field.
**[Likely]** The nearest precedent is Azure's separate permission for a web application's settings,
`Microsoft.Web/sites/config/Write`, "Update Web App's configuration settings", beside `Microsoft.Web/sites/Write`.
**[Certain]** for the quote (https://learn.microsoft.com/azure/role-based-access-control/permissions/web-and-mobile).
Someone has to list the keys, and a key nobody listed waits for a deploy or for a person with `write`. The `storage`
part has no ceiling of its own: the environment's policy is the only limit on what a holder may grow. Providers do
the first work, and none has: until a provider lists its keys, its parts and its marked actions, the narrower rights
reach nothing on its type (§7.1, §13). These rights close the open point of 2026-11-19, that no operations role
holds write. The blanket `{type}/settings/write` that I suggested then, for every key of `spec.settings`, is
withdrawn, because a setting can be a VPN route: BookStore's VPN gateway declares
`["Peers:0:Routes"] = "10.20.0.0/16"` as a literal setting. **[Certain]**

**The predefined roles (decided by you, 2026-11-21, decision 42; the Operator row is decision 29).** "Predefined" is
what this document called "built-in", and the two words mean the same. Nobody redefines a predefined role (decision
40). A predefined role still changes with an RM upgrade, when a provider adds a type or marks an action. The role
names Incident Responder and `{Namespace} Administrator` are mine and **[proposed]**.

| Role | Holds |
| --- | --- |
| Owner | Everything a wildcard matches, and by name `Cohesion.Resources/private/read`, `locks/delete`, `roleDefinitions/write` and `escalate` (below). No wildcard matches a Sensitive action, so Owner holds one only through a role that names it |
| Contributor | Everything except `Cohesion.Authorization/*` writes and `*/move`. It holds `{type}/write`, so every part and every setting |
| **Application Deployer** | Contributor, plus `roleAssignments/write`, `locks/write` and `roleDefinitions/write`, limited to its own application and to roles within its own rights. Deleting a lock stays Owner-only (`locks/delete`). CI gets this, not Owner. A deploy never removes a lock that its document did not declare (decision 35), so a pipeline never needs that right for a lock made through the API. A deploy whose document drops a lock it declared before is refused unless an Owner sends it or removed the lock first. That is intended: unlocking takes an Owner, in code as in a UI |
| Reader | `*/read` |
| Diagnostics Reader | `Cohesion.Resources/private/read`, which a reader of a resource needs on top of `{type}/read` to see its private children (§10.5). Beside this role only Owner holds it. A caller who holds it, also holds `pause` on a resource and is the holder of its hold writes that resource's private children (§10.5) |
| **Operator**, decision 29 | Operate every resource in scope. It holds `*/read`, every action a provider marks `Operate` (restart, scale within the declared range, read logs) and `*/settings/write`, which reaches operable keys only (above). The declared range is the range in the last deployed document. It holds no Sensitive action and no `{type}/write`, so of spec it changes what was marked for it and nothing else |
| Incident Responder | `pause` and `resume` on every type. The RM defines both actions itself, so this is the one role that holds a Sensitive action on every type. Alone it only stops the reconcile (§10.5) |
| Access Administrator | `*/read`, `Cohesion.Authorization/*` within its scope, and `delegate` (below) |
| Deny Administrator | `denyAssignments/write`: it writes operator denies, at environment or group scope only |
| What-If Reader | `environments/whatIf` and nothing else. The example's access file gives it to pull requests |
| `{Namespace} Reader`, `{Namespace} Contributor`, `{Namespace} Operator` | Written out by the provider (§7.1). Its Operator is the type's `read`, its actions marked `Operate` and its `settings/write`. `Cohesion.Database Operator` does not hold `storage/write`, because growing a volume costs money and cannot be undone: that is a default you kept |
| `{Namespace} Administrator` | The provider's Sensitive actions, by name. For IdentityHub: `rotate-signing-key`, `approve-schema-change`, `restore` and `rollback-store` |

One mark feeds two roles: an action marked `Operate` goes to Operator and to the provider's Operator. Three rows are
new. Incident Responder is there because no role named `pause` or `resume`. A provider's Administrator is there
because a wildcard never matches a Sensitive action: `Cohesion.IdentityHub Operator` held `actions/*`, so nobody held
`rotate-signing-key`. What-If Reader is the role the example already assigned and this table lacked. What the table
costs: three more roles to explain, `Cohesion.IdentityHub Operator` loses `actions/*`, a repair below a composite
takes two roles (Incident Responder and Diagnostics Reader, §10.5), and a DBA group cannot grow a volume with a
predefined role, so it needs a custom one (below).

**[proposed]** Since the second revision of 2026-11-22 three of the four actions in the table's last row have a
narrower subject, and the row itself is unchanged. `approve-schema-change`, `restore` and `rollback-store` act on a
hub's private database, and on a hub whose declaration names a database each is refused with `StoreNotOwned` (§7.1).
No role of `Cohesion.Database` gains anything for it here. What a Database role may do about restore and schema
approval is an open question at the end of §15, and it now also decides who restores identity's data when the
database is a declared one.

**How an AppHost writes access (decision 22).** Access to one resource is inside its declaration. Access to the
whole application is one statement near the end of the file. Since 2026-11-21 there is a third place (decision 43): a
role this application defines stands after the lines that read other applications and before the first declaration,
above the declarations that use it. A role assignment is a role and a principal, in the same order in both places:

```csharp
var ordersDbKeeper = app.Authorization.AddRoleDefinition("orders-db-keeper", new()
{
    Description = "Operate orders-db and grow its volume.",
    BasedOn = Roles.Database.Operator,
    Permissions = [Permissions.Database.StorageWrite],
});
Lock = ResourceLock.CannotDelete,
RoleAssignments = [new(ordersDbKeeper, Principal.Group("orders-dba"))],
AllowBind = ["orders"],
OperableSettings = ["Checkout:*"],
app.Authorization.AddRoleAssignment(Roles.Operator, Principal.Group("orders-oncall"));
```

- Emit must write them as `Cohesion.Authorization` resources (`locks`, `roleAssignments`), each scoped to the
  resource or the application that declared it. The stubs only count them. **[Certain]** for the stubs. A role
  definition is emitted as a `roleDefinitions` resource of the application, and `OperableSettings` as
  `spec.operableSettings` of its resource.
- `AddRoleDefinition` names the type in the verb, as `AddRoleAssignment` does (reading rule 2 of §11.4), and returns
  the role as a typed value, which is what an assignment names. `Permissions.<Area>` is generated from the provider's
  attributes (§7.1): it has a member for each permission a custom role may hold and none for a guarded name. The
  rules for a custom role are under "Custom roles" below, and those for `OperableSettings` are above.
- `AllowBind = ["orders"]` becomes a role assignment that grants the type's `bind` action to the application
  `orders`. The names are strings, because the owner cannot reference the applications that depend on it without a
  cycle, so a misspelled name is found at admission and not by the compiler.
- A lock on a physical resource covers its private children: `Lock = ResourceLock.CannotDelete` on `logs` protects
  the volume that the builder surface locked by hand.
- **[proposed]** A role of one area fits a resource of that area. `Roles.Database.Operator` on a web application
  throws on its line.

When each mistake in a role or in `OperableSettings` is caught (decision 43; the error names are mine and
**[proposed]**):

| When | What is caught |
| --- | --- |
| Does not compile | A misspelled or guarded permission, which `Permissions.<Area>` does not have. `BasedOn = ordersDbKeeper`: a base is a predefined role, and `AddRoleDefinition` returns another type. An assignment of a role whose declaration was deleted |
| Throws on its line | A name that breaks the name rule or is reserved. A second role of the same name. A role with no base and no permission. In `OperableSettings`: a bare `*`, a pattern that is not whole segments, or a key in a section the type reserves |
| Refused at admission | Each line rule again, on the document, because a document can be written by hand. Then `RoleEscalation`, `RolePermissionUnknown` and `RoleNotFound` |

**Where an entry came from, and what a deploy does with it** (§6.1; decision 35, decided by you on 2026-11-21). What
an AppHost writes is one of two ways to make an authorization entry. The other is a principal through the API (§5.2):
an Owner who locks `orders-api` in a UI or adds a bind grant, an Access Administrator who gives an incident team
Operator on `orders-db`, a Deny Administrator who writes a deny. Which roles an Access Administrator may give is the
`delegate` rule below: Reader, Operator, a provider's Reader and a provider's Operator, and Contributor and above take
an Owner. The price is that an Access Administrator can make itself Operator anywhere in its scope. Decision 34, in
this document's wording, says that a deploy makes each resource exactly what its document says, and the document says
nothing about those entries. That wording, read literally, would have the next deploy remove them without a word, or
fail on a lock it may not delete. The Azure rule you named does not do that: Azure leaves such a lock and such a role
assignment alone (below, **[Likely]**). So the wording needs these:

- **Every entry records its origin.** A lock, a role assignment, a bind grant and a deny each store `origin` and
  `originUid` (§5.3). The origin is `document`, with the application whose document declared the entry; `accessFile`,
  for an entry the access file declared; `api`, with the principal who made it; or `system`, for an entry the RM
  writes for a composite, which is its own deny (§10.5). The first two are declared entries. The third is an API-made
  entry. A system entry goes with its composite, and no deploy, PATCH or API call writes or removes it. The origin is
  set by the route an entry came through, never by the caller (§5.2). A role definition records its origin in the
  same way: `catalog`, `document` or `accessFile` ("Custom roles", below). It has no origin `api`, because the API
  defines no role.
- **A deploy creates, changes and removes only the entries its own document declared.** An entry that the last
  deployed document declared and the new document does not is removed (a dropped lock excepted, see the role table
  above). A declared entry that someone removed through the API comes back with the next deploy: a removed lock on
  `orders-db` returns, as §10.2 says of grants declared in code.
- **A deploy never touches an API-made entry.** The lock on `orders-api` and the incident team's role outlive every
  deploy of orders. An assignment made through the API names a predefined role (decision 43), so no deploy and no
  `access apply` changes which permissions it names. What a deploy still moves under it is the operable keys of the
  resource (above). The price is that a UI hands out predefined roles only. `what-if` lists the API-made entries at
  the application's scopes under `Not in code`, so that they are seen, and the deploy leaves them alone. An API-made
  entry goes only with its scope: when a deploy drops the resource it sits on, after the lock check, or when someone
  deletes that resource through the API, the entry is deleted with it, and a resource that a deploy creates again does
  not get it back. `what-if` lists the entries that a drop would delete with the drop.
- **A bind grant follows the same rule.** `AllowBind = ["orders"]` is a declared entry. A bind grant that an Owner
  adds through the API for another application, say `reports`, is a separate entry with the origin `api`. An
  Application Deployer may add one in its own application too: it holds `roleAssignments/write` and the type's `bind`
  there, so the subset rule at assignment admits the grant. An Access Administrator cannot add it: that role holds no
  `{type}/bind`, and `delegate` covers four kinds of role only, so the subset rule refuses the grant. Whether
  `delegate` should reach a bind grant is an open question of §15. A deploy of the owning application leaves the
  grant alone, so the edge of `reports` stays `Bound`. When the code removes a name from `AllowBind`, that deploy
  removes the grant and the edges of that application go `BindRevoked`. `what-if` lists it under `Changes from code`
  with the applications that lose the grant and the number of edges, by application name and count only.
- **`access apply` follows the same rule for its own file.** The access file is the environment-access document: a
  second document kept in source, with the groups, role definitions, role assignments and denies of an environment.
  Its assignments name the file's own roles or predefined ones, at any scope of the environment, and never a role that
  an AppHost defines: that is refused with `RoleNotFound`. `access apply` is the PUT of that file (§5.2), and the
  route gives its entries and its role definitions the origin `accessFile`. `cohesion access apply --escalate` asks
  for `escalate` (below). An `access apply` creates, changes and removes only the entries whose origin is that file.
  It never removes an entry that a principal made through the API or that an application's document declared. The same
  holds the other way: a deploy of orders does not remove the Application Deployer assignment that the access file
  gives the orders pipeline at the application's scope, although the orders document does not declare it.
- **A deploy never has to remove what a principal made through the API.** A lock an Owner set, an assignment that
  needed `delegate` or `escalate` and a Deny Administrator's deny took more than write to make, and a deploy leaves
  each of them alone. The one case where a deploy needs an Owner is its own document dropping a lock it declared (the
  role table above). A lock that denies the write or the delete, a deny and the environment's policy still refuse a
  deploy, as they refuse any write, and §6.1 lists what else can. That is access and policy, not a conflict with a
  PATCH of a resource the deploy declares (§6.1).

Azure leaves a lock and a role assignment made in the portal alone too, **[Likely]** by inference. The inference does
not reach a bind grant or a deny. A lock and a role assignment are extension resources there, separate from the
resource they sit on: "An extension resource is a resource that modifies another resource. For example, you can assign
a role to a resource. The role assignment is an extension resource type."
(https://learn.microsoft.com/en-us/azure/azure-resource-manager/bicep/scope-extension-resources) **[Certain]** for the
quote. Even complete mode does not delete a lock or a role assignment that the template leaves out; §6.1 names that
page. No page says in one sentence that a redeploy of the target leaves a lock made in the portal in place. That last
step is the inference.

**Custom roles (decided by you, decisions 40 and 43).** On 2026-11-20 you chose "New roles under new names" on a
decision card: nobody redefines a predefined role, and a team writes a named role in its AppHost, based on a
predefined one. How such a role works is decision 43, of 2026-11-21, and with it two things I added: the access file
may define roles too, and a role may have no base. The names are mine and **[proposed]**. What they do is decided.

- **Members.** `name`, `description` (required), `basedOn` (optional, one predefined role) and `permissions` (literal
  permission names, no wildcard). A role only adds: it never takes a right away from its base.
- **What it can never hold.** Six names are guarded: `private/read`, `locks/delete`, `denyAssignments/write`,
  `roleDefinitions/write`, `escalate` and `delegate`. No custom role holds one, named or through its base. A base
  never carries a Sensitive action either: a custom role holds one only if `permissions` names it. A base that would
  then carry nothing, such as Incident Responder, is refused.
- **Names.** A custom role's name follows the rule for a resource name: lowercase letters, digits and hyphens. A name
  that equals a predefined one when case, spaces and hyphens are ignored (`owner`, `access-administrator`) is refused
  with `RoleNameReserved`. The words go in `description`.
- **Where it lives.** A role definition records its origin, as an authorization entry does (above): the route that
  wrote it. Its home scope is where it exists. An assignment may name it at that scope or below, and changing it
  needs `roleDefinitions/write` there.

  | Origin | Written by | Home scope |
  | --- | --- | --- |
  | `catalog` | The RM and the providers, compiled in | Wherever the role may be assigned today |
  | `document` | A deploy of the AppHost that declares it | That application |
  | `accessFile` | `access apply`, sent by an Owner | The environment |

- **Which assignment may use it.** In the first version an assignment names a custom role only from the origin that
  defined it. A document's declared assignments name that document's roles. The access file's assignments name the
  file's roles, at any scope of the environment. An assignment made through the API names a predefined role. So no
  deploy and no `access apply` changes which permissions somebody else's assignment names, and a deploy never touches
  an assignment made through the API. One thing still moves under another person's assignment: the operable keys of a
  resource (above). What it costs: a UI hands out predefined roles only, and an AppHost cannot assign a role that the
  access file defines. The answer you did not choose lets a UI assign an AppHost's role, and a deploy that changes
  the role would then change every right that a UI-made assignment grants.
- **What a deploy does with it.** Declared: created, after the checks under "Rules" below. Changed: replaced, and the
  document's own assignments follow. Dropped: removed. A document that still assigns a role it no longer declares
  does not compile, and one written by hand is refused with `RoleNotFound`.
- **It follows its base.** A role's resolved rights are its base, as the running RM build defines it, plus its
  `permissions`. After an upgrade the RM emits `RoleExpanded` for every role, predefined or custom, whose resolved
  rights grew, and `RoleNarrowed` for a loss (§9.6). What it costs: a custom role changes at an RM upgrade without
  its author acting, and an event is the only notice. The answer you did not choose is a copy: the role keeps the
  rights it had when it was deployed, goes stale, and has to be deployed again to gain a new action, but nothing
  changes unseen.
- **The store and the routes.** A definition is a row of `ROLE_DEFINITION` (§5.3). The row stores permission names,
  never bits, and each RM build resolves the names, so one access file still fits every RM. The API defines no role
  in the first version. It reads them, with `roleDefinitions/read` (§5.2).
- **Precedent,** each **[Certain]** for the quote, from pages fetched on 2026-11-20. Azure does not let anyone
  redefine a predefined role either: "Note that you can't update built-in roles."
  (https://learn.microsoft.com/en-us/azure/role-based-access-control/custom-roles-portal#update-a-custom-role) Azure
  has no base to follow, which is the copy you did not choose: "If an existing role does not quite have the
  permissions you need, you can clone it and then modify the permissions."
  (https://learn.microsoft.com/en-us/azure/role-based-access-control/custom-roles-portal#clone-a-role) Google Cloud
  copies too, and warns about it: "If you base your custom role on predefined roles, we recommend routinely checking
  those predefined roles for permission changes." (https://docs.cloud.google.com/iam/docs/roles-overview)

The access file writes a role of the same shape, here for every database of the environment:

```jsonc
"roleDefinitions": [
  { "name": "database-keeper", "description": "Operate every database and grow its volume.",
    "basedOn": "Cohesion.Database Operator",
    "permissions": [ "Cohesion.Database/databases/storage/write" ] } ],
"roleAssignments": [
  { "principal": { "group": "dba" }, "role": "database-keeper", "scope": "/environments/{env}" } ]
```

A custom role may name permissions of two areas, for example of a third party's type and of a web application. This
document does not yet say on which resource such a role may be assigned, and §15 lists the question.

**What `Workloads.Operator` means now (decision 29).** Plainly: at application scope it grants nothing on an area's
resources. The role holds actions on `Cohesion.Workloads/workloads`. Since §7.10 the workload that runs `orders-api`
is a private child of a `Cohesion.Web/applications` resource, and the lock of §10.5 denies `*/actions/*` on
everything below that resource. An on-call group that held `Workloads.Operator` on the orders application could
restart nothing. The role keeps its meaning in one case, a low-level workload declared through `app.Workloads`, and
there it belongs in that resource's `RoleAssignments`. The surface refuses the empty case: an area's role at
application scope, in an application that declares no resource of that area, makes `RunAsync` throw.

**Operator (decision 29, decided by you on the card of 2026-11-21).** `Roles.Operator` is a predefined role that
means "operate every resource in scope". It holds `*/read`, every action that a provider marks `Operate = true`
(restart, scale within the declared range, read logs) and `*/settings/write`, which reaches operable keys only
(above). Sensitive actions stay out, by the wildcard rule below, and so does `{type}/write`. What it costs: every
provider must mark its actions and list its keys, and a provider that marks too much widens the role for everyone who
holds it. Decision 41 adds a cost: every existing assignment of Operator gains a write at the upgrade, on each type
whose provider lists a key. The answer you did not choose was a separate predefined role for settings, which every
on-call group would then need beside Operator. An area's role on one resource stays (`Roles.Database.Operator`), with
its contents written out by its provider. `Roles.IdentityHub.Operator` on the identity application does not stay as
it was: it loses `actions/*` and keeps the actions marked `Operate`, and the four Sensitive actions of IdentityHub
belong to `Cohesion.IdentityHub Administrator`.

**Rules, with the critique's fixes built in.** The first seven are the rules for handing out rights, decided by you
on 2026-11-21 (decision 44). Three of them were here before: deny wins, the subset rule at assignment, and wildcards
never match a Sensitive action. The names are mine and **[proposed]**. What they do is decided.
- **Inheritance is additive; deny wins.** Effective rights are allows minus denies, over the containment chain and
  every principal in the caller's expanded set. A deny names permissions, never roles, and no role subtracts. A deny
  of `{type}/write` refuses every change of spec, by whatever right, and a deny of a narrower permission refuses only
  a request that relies on it (step 3 of the PATCH check above).
- **The subset rule at definition.** Declaring or changing a role needs `roleDefinitions/write` at its home scope,
  and every right the role resolves to must be inside the sender's own rights there. Otherwise the request is refused
  with `RoleEscalation`. A deploy checks what its document adds or changes against the last deployed document. A role
  or an assignment that is the same in both is not checked again, and one that left the document and comes back is
  checked as new. What it costs: a pull request can still hand out everything the pipeline does hold. Branch
  protection guards that, not the RM.
- **The subset rule at assignment.** Creating an assignment needs `roleAssignments/write` at the scope, and the
  role's resolved rights must be a subset of the caller's own effective rights there.
- **`escalate` lifts both subset rules for one request.** It has three limits. Only Owner holds it. It counts only
  where the caller is Owner at the environment's scope. And the request has to ask for it: `cohesion deploy
  --escalate`, `cohesion access apply --escalate` or `?escalate=true`. Without the flag an Owner's request is checked
  like any other. It never stands in for `roleDefinitions/write` or `roleAssignments/write`. Every use is recorded on
  the operation, and `what-if` names each role and assignment the flag would admit. Why it is needed: no wildcard
  matches a Sensitive action, so nobody holds one to pass on, and without `escalate` nobody could hand out the first.
  Kubernetes has the same rule and the same way out: "You can only create/update a role if at least one of the
  following things is true: You already have all the permissions contained in the role [...] You are granted explicit
  permission to perform the escalate verb". **[Certain]** for the quote
  (https://kubernetes.io/docs/reference/access-authn-authz/rbac/#privilege-escalation-prevention-and-bootstrapping).
  By convention no pipeline is Owner at the environment: the example's access file says "CI never gets Owner". The RM
  does not enforce that. What it costs: a pipeline that holds neither a Sensitive action nor Owner of the environment
  cannot hand one out. The first assignment of Incident Responder or of a provider's Administrator is therefore an
  Owner's `access apply --escalate` (§9.9). An AppHost gives its own on-call `pause` only through a deploy whose
  sender holds `pause`, or that an Owner of the environment sends with `--escalate`, and by default no pipeline holds
  `pause`: that is a default you kept. After the Owner's deploy the pipeline carries the role unchanged and is not
  checked again.
- **`delegate` lets an Access Administrator give four kinds of role.** It lifts the subset rule at assignment only,
  and only for four kinds of predefined role: Reader, Operator, a provider's Reader and a provider's Operator. None
  of them holds `{type}/write`, a `delete`, a Sensitive action or a write permission of `Cohesion.Authorization`.
  Without it an Access Administrator, who holds `*/read` and `Cohesion.Authorization/*`, could give nothing beyond
  read. Kubernetes has a `bind` verb for this and limits it by role name, on the page quoted above. **[Certain]** What
  it costs: an Access Administrator can make itself Operator anywhere in its scope, and that Operator changes operable
  settings. Contributor and above take an Owner. The answer you did not choose is Azure's, **[Likely]**: whoever may
  write assignments may assign any role. It needs neither right, drops the subset rule at assignment, and makes every
  Access Administrator and every Application Deployer as strong as an Owner in its scope.
- **A name that was never checked is suspended.** Each name in a custom role's `permissions`, and its base, records
  the operation that admitted it. A name is suspended when this RM build would check it differently than that
  admission did: it did not resolve then, or it was not Sensitive then. A suspended name grants nothing, the role's
  GET lists it, and the RM emits `RolePermissionSuspended`. The next deploy or `access apply` checks that role again
  although its text did not change. This holds for every custom role, whatever its origin.
- **Wildcards never absorb Sensitive actions or guarded names.** Among roles, wildcards exist in predefined roles
  only, and they never match a Sensitive action or one of the six guarded names. A wildcard in a deny matches
  everything, Sensitive actions included, so a composite's system deny (§10.5) still beats every role. When a role,
  predefined or custom, gains rights after an upgrade, the RM emits `RoleExpanded`, and `RoleNarrowed` when it loses
  some (§9.6). An unknown action in a platform namespace this RM does not serve is a warning (`Inapplicable`), so one
  environment-access document can apply to every RM. A name the RM should know and does not is refused with
  `RolePermissionUnknown`.
- **Principals are pinned by id.** Assignments name principals and resolve them per environment, then pin
  `status.principal.id`. If the name later resolves to a different object, the assignment goes inert with
  `PrincipalReplaced` until an Access Administrator acknowledges it. Denies exclude principals by id only. A group
  named in any assignment is role-assignable: changing its membership needs the union of its roles.
- **`bind` is level-triggered.** The edge records the consuming application as its holder, and is re-checked on
  every authorization change touching the target. A revoked edge sets `DependenciesReady=False` with
  `BindRevoked` and stops propagating outputs (§6.2).
- **A move is a delete from the source.** It checks `delete`, denies and locks on the source chain, and `write` on the
  destination. A deny may never exclude its own author. In the first version only an application moves, between
  groups. No resource moves between applications through the API (below, decision 38).
- **Application DELETE runs as a deploy of an empty document.** Each contained resource is checked for `delete`, locks
  and in-use first. `?force=true` is a separate action. **[proposed]** The API-made authorization entries at the
  application's scopes go with it, by containment (§5.2).
- **Refs are checked against their stored uid.** If a path now resolves to a different `uid` than its edge holds, the
  PUT fails with 409 `RefTargetChanged` until an explicit rebind. That 409 is about identity. A PATCH changes spec and
  no `uid`, so it is never the answer to an earlier PATCH (§6.1). Aliases after a move live as long as an edge uses
  them, not on a timer.
- **Nothing is created through the API inside an application in the first version** (§5.2; decision 38, decided by you
  on 2026-11-21). No route creates a resource there. Resources come from documents, and a UI changes and operates what
  exists. Authorization entries are the one exception (above). A role definition is not an exception: it comes from a
  document or from the access file, and the API only reads it.
- **No resource moves between applications through the API in the first version** (decision 38). Two documents would
  contradict such a move. If `orders-db` moved from orders to reports, the orders document would still
  declare it, so the next deploy of orders would create a second, empty `orders-db`, and no document of reports would
  declare the one that moved. The move waits until both documents can express it. An application still moves between
  groups, because the environment's document declares its group (§4.3).
- **Group placement is declared,** in the environment document (§4.3), not a `--group` flag. An unlisted application
  lands in a configured default group, never silently at the root.
- **Operations and events are authorized as `read` on their target,** private rule included. Collections are
  filtered. A parent's cause names a private child by role ("store tier") for a reader without `private/read`.
  Denied requests write no operation rows.

| Request | Requires |
| --- | --- |
| `GET {id}` | `{type}/read` on the chain; a private resource also needs `private/read`, else 404 |
| `GET` of the list of applications, of an application's resource list or of its last deployed document (decision 38, and for the document the first sentence of decision 36), and **[proposed]** of an application | `applications/read` **[proposed]**. An application's resources are filtered by `{type}/read`, and the document also needs `{type}/read` on every resource it declares (§5.2) |
| `PUT` of the application document, which is a deploy | `applications/write`; per changed resource `{type}/write`; per dropped resource `{type}/delete`, locks and in-use; per cross-application `$ref` target `{targetType}/bind`; per declared assignment the subset rule at assignment; per declared role `roleDefinitions/write` in the application and the subset rule at definition. A role or an assignment that is the same as in the last deployed document is not checked again, and one that left the document and comes back is checked as new. `?escalate=true` lifts both subset rules for an Owner of the environment (above). A resource whose stored spec already equals the document is not a changed resource, and no check runs on it (§6.1). A resource whose only change is an override undone is a changed resource, and no check looks at who made the override: no field has an owner (decision 34). Dropped means that the last deployed document declared the resource and the new one does not (decision 35). The same holds for a declared authorization entry, and removing a declared lock takes an Owner |
| `PATCH {id}` | `{type}/write`, or for every changed path the part that covers it, or `{type}/settings/write` at an operable key of `spec.settings`. One uncovered path refuses the whole PATCH with 403 `PathNotPermitted`, and the six steps of the check are above (decision 41). It is admitted as a PUT of the resource it would produce (decision 38): stages 2 and 3 of §7.5 on the merged spec, `{targetType}/bind` for a reference it adds, and `FieldNotPatchable` for a field its type marks as not patchable (§6.1). A PATCH of a private child answers 404 to a caller without `private/read` and 409 `OwnedByComposite` otherwise (§7.1). The holder of a hold on its composite is excepted while it is the holder, still holds `pause` there and holds `private/read` (§10.5) |
| `POST {id}/actions/{a}` | `{type}/actions/{a}`. `scale` patches spec for the caller without `{type}/write`, within the range of the last deployed document, and what it leaves is an override (§6.1). The PATCH that the RM sends for an action passes only if every changed path is one of the action's `PatchesSpec` paths (above). `pause` and `resume` are Sensitive and set and lift a hold (§10.5). Incident Responder holds both on every type. **[proposed]** Whoever holds `pause` on a resource may also `resume` it |
| `DELETE {id}` | `{type}/delete`, locks, in-use |
| `PUT` or `DELETE` of an authorization entry at a scope **[proposed]** | `locks/write` or `roleAssignments/write` at the scope. An assignment made here names a predefined role, and the subset rule at assignment is checked on the role's resolved rights; `delegate` lifts it for four kinds of role, and `?escalate=true` for an Owner of the environment (above). Deleting a lock takes `locks/delete`, which only Owner holds. A deny takes `denyAssignments/write`, the Deny Administrator's right. The entry is API-made, and no deploy touches it |
| `GET` of the role definitions at a scope, or of one of them | `roleDefinitions/read` at the scope. The API reads role definitions and defines none ("Custom roles", above; §5.2) |
| `POST` of `whatIf` | The rights of the write it simulates, or `environments/whatIf`, the one permission of What-If Reader, which is how a pull request runs `what-if` without holding the rights of the deploy. **[Likely]** for the first half: it is the rule of §5.2 from before 2026-11-21, and nothing decided since withdraws it |
| `GET` of the authorization entries at a scope | `locks/read`, `roleAssignments/read` or `denyAssignments/read` at the scope; the list is filtered by it, and each entry is listed with its origin (§5.2) |
| `PUT` or `PATCH` of the environment's document **[proposed]** | `environments/write` **[proposed]** (§5.2) |
| `PUT` of the access file **[proposed]** | `Cohesion.Authorization/*` writes at the environment, with the subset rule at assignment; a deny in the file takes `denyAssignments/write`, the Deny Administrator's right. A role the file defines takes `roleDefinitions/write` at the environment, which an Owner holds, and the subset rule at definition. `--escalate` lifts both subset rules for an Owner of the environment. Its entries and its role definitions carry the origin `accessFile` (§5.2) |
| Application move between groups | Source: `applications/delete` semantics; destination: `groups/write` |
| Resource move between applications. Not in the first version (decision 38) | Source: `{type}/delete` semantics; destination: `{type}/write`. The row stays for the version that offers the move |
| Agent report or action pull | The workload's own platform identity, for its own uid only |

**[proposed]** A deny is written through the same route as a lock and a role assignment (§5.2), under the type name
`denyAssignments`, and it is an API-made entry. A bind grant is a role assignment and needs no type name of its own.
Break-glass has no entry type either: the hold carries its exception, for a holder who also holds `private/read`
(§10.5). A role definition has a type name of its own, `roleDefinitions`, which the API only reads.

**Fine print** **[proposed]** (decision 45). These rules close corners of decisions 41 to 44. Skip them unless you
want to check a corner. Each is mine and waits for your word.

- **Generator refusals.** A type named `settings`, `actions` or like one of its parts. A part whose paths contain or
  lie under `spec.settings` or `spec.operableSettings`, or overlap another part's. A `PatchesSpec` path that is `spec`
  or `spec.settings` as a whole: inside `spec.settings` an action names operable keys only.
- **Settings.** A `null` at an operable key is admitted: it returns the key to what the document says. So an Operator
  may reset another person's override at an operable key, which answers part of an open question of §15. A developer
  who lists a section vouches for every key in it, a key added later included.
- **Roles that stop resolving.** A stored name, or a base, that no longer resolves grants nothing, and the role's GET
  lists it. Nothing is rewritten.
- **Routes.** A PUT or DELETE of a role definition answers 405. An assignment made through the API that names a
  custom role is refused with `RoleNotAssignableHere`. A guarded name or a wildcard in a role written by hand is
  refused with `RolePermissionNotAllowed`.
- **Store.** A catalog role has no row, and its `roleUid` is fixed in the catalog. The key is home scope and name. A
  write of a definition is an authorization write: it goes through the change feed and returns an epoch. The row also
  holds the principal, the time and the operation.
- **Events.** An event about a custom role sits on its definition, and one about a predefined role on the
  environment. Both are read with `roleDefinitions/read`. A part or an action whose paths changed counts as a change
  of every role that holds it.
- **Locks and denies.** A PUT that lowers a lock from `ReadOnly` to `CannotDelete` takes `locks/delete`. Writing and
  removing a deny both take `denyAssignments/write`, and a deny never names a permission of `Cohesion.Authorization`.
- **The hold.** A `pause` by a caller without `private/read` is refused while the current holder has the exception
  (§10.5).
- **`what-if --as`** answers which checks the named principal fails. It never lists what a principal holds. A caller
  with `environments/whatIf` may use it.

**Evaluation.** `ResourceManager.Hosting` keeps an in-memory `AuthorizationIndex`: scope parent pointers, allows and
denies per scope, versioned by an epoch. One immutable node per scope, copy-on-write of the changed scope only, swaps
coalesced on a short tick. Each check walks at most about 8 scopes with no store round trip. **[Likely]**
- **No stale reads after a revocation.** Authorization writes return an epoch, and a write of a role definition is one
  of them (**[proposed]**, the fine print above). Mutations, and reads that return secrets, carry it, and a replica
  waits a bounded time until its index reaches that epoch (Zanzibar's zookies). The set of disabled principals lives
  in the index, because tokens outlive revocation (up to 24 hours today). **[Certain for the 24-hour cap]**
- **Tokens carry `sub`, `client_id` and `aud` only.** Never roles or groups: they depend on scope and change on a
  move.

### 10.7 Ship order

1. **Now, because it is cheap now and costly later:** `uid` identity with path aliases; `parentUid`, `ownerUid`,
   `applicationUid` and `visibility` columns; environment-neutral documents; drivers that label by `uid`;
   per-resource agent identities.
2. **RBAC v1 (option A, which is B2 at depth 0):** environment, application and resource scopes; the generated
   catalog; assignments in documents and through the API, each entry with its origin, so that a deploy removes only
   what its own document declared (§10.6); level-triggered `bind`; the private-child lock; locks; `checkAccess`.
   Principals: service principals and the Local device-flow user. The roles of §10.6 come in two steps, and the order
   is mine:
   - **Step 1, permissions and predefined roles.** `{type}/settings/write` with operable settings, the parts,
     `Operate` and `PatchesSpec` on actions, the six steps of the PATCH check, the role table, the subset rule at
     assignment, `escalate`, `delegate` and the hold's exception. It lets a UI change something for an on-call group,
     which it could not do before.
   - **Step 2, custom roles.** The `ROLE_DEFINITION` table and its read routes, `AddRoleDefinition`, the access file's
     `roleDefinitions`, the subset rule at definition, and the events `RoleExpanded` for every role, `RoleNarrowed`
     and `RolePermissionSuspended`. The DBA group that grows a volume waits for this step.
3. **Groups (B2):** group resources, the closure table, application moves, delegated Access Administrator, operator
   denies. No ID changes. "Delegated" here means the role assigned at a group's scope, not the `delegate` right of
   §10.6.
4. **Later:** narrow-only label conditions, views, human federation in IdentityHub, data-plane actions (the role
   format reserves a `dataActions` field now).

---

## 11. The AppHost, redesigned

### 11.1 What it is now

The AppHost is a **compiler front end**. It declares the application, one statement per resource, and emits one
document. It orchestrates nothing. **[Likely]**

```mermaid
flowchart LR
    subgraph repo["Developer repository"]
        AH["BookStore.Orders.AppHost<br/>Sdk.Application"]
        P1["BookStore.Orders.Database<br/>Sdk.Database"]
        P2["BookStore.Orders.Api<br/>Sdk.Web"]
    end
    AH -->|"cohesion run"| RUN["One process: embedded RM<br/>inprocess drivers, programs on threads<br/>same SQL store as prod"]
    AH -->|"cohesion emit, --view platform"| DOC["application.json"]
    AH -->|"cohesion what-if --env prod"| WI["RM admission, plan, preflight<br/>what the deploy would change [proposed]<br/>no writes"]
    AH -->|"cohesion deploy --env prod"| PUB["dotnet publish containers<br/>programs and tier artifacts"]
    PUB -->|"digests into spec.artifacts"| PUT["PUT the document to the prod RM<br/>each declared resource becomes what it says"]
    P1 -.->|"type argument Projects.X"| AH
    P2 -.->|"type argument Projects.X"| AH
```

| Command | What happens |
| --- | --- |
| `cohesion run` (or `dotnet run` on the AppHost) | Starts an embedded RM with the in-process drivers in one process, deploys the document and each referenced application's stand-in to it (§11.3), runs each program on its own thread in its own `AppEnvironmentScope`. **[proposed]** Each run is a deploy, so a change made through the local API does not survive the next run |
| `cohesion emit [--view <platform>]` | Writes the document, or one platform's projection, with every stage-1 check (§7.5) |
| `cohesion what-if --env <env> [--as <principal>]` | Asks the target RM to admit, plan and preflight, and to check access, without writing. **[proposed]** It prints `Held` first for a held resource, then two headings, `Changes from code` and `Changes from the environment or the type`, then the notices that apply (§6.1). A change made through the API that the deploy would reset is a line under `Changes from code` like any other: it says what the resource becomes and what applying that costs, and it has no mark, no author and no time. Since 2026-11-21 `Changes from code` also lists each role added, changed or dropped, the declared assignments that follow, the operable keys added and removed, and each role and assignment that `--escalate` would admit (§7.5, §10.6) |
| `cohesion deploy --env <env> [--escalate]` | Publishes each project's container (and each tier artifact), folds the digests into `spec.artifacts`, then PUTs the document. The PUT makes every resource the document declares exactly what the document says, and it is never refused because of an earlier PATCH (decision 34). **[proposed]** The deploy's operation lists what it did under the same headings as `what-if`, and the command prints that list. Decided by you on 2026-11-22: the list has no heading for what the deploy undid, and the command has no gate for pipelines (below). `--escalate` asks the RM to lift the two subset rules for this one deploy, and it counts only for an Owner of the environment (§10.6) |

A non-local RM only ever receives images. Program sources and project paths never leave the developer's machine or
CI. **[Likely]**

Each command is an argument to the AppHost's own `RunAsync(args)`: `dotnet run -- emit --view kubernetes` is `cohesion
emit --view kubernetes`. **[proposed]** One option is the CLI's alone: `--escalate`, since 2026-11-21 (§10.6). The
compiled AppHost's own `deploy` takes `--env` only. Whether it gains `--escalate`, which the stubs' `deploy` does not
have, is open: that belongs to the next walk through the AppHost surface, which this revision does not change. Two
things about the commands are new with §7.10.

- **`emit` and `what-if` print every effective value with its source:** the environment, the type's default, the
  AppHost, the hatch or a platform rule. That is a requirement of the model, because the file no longer shows the
  value. A local run prints the effective instance count of every physical resource with the reason. **[Likely]** An
  override is not a sixth source, because it does not last. **[proposed]** `what-if` prints the value the deploy puts
  in its place, with that value's source, as a line under `Changes from code`, and nothing on the line says that it
  replaces an override. Who is shown the value the resource has now is in §6.1. A default is never written into spec
  or into the last deployed document, so the printed source stays true (§6.1).
- **A wrong word is an error, never a default.** An unknown command, an option the command does not have, a view of
  a platform that is not a target and a missing `--env` print one sentence and the usage line and return exit code 2.
  **[Certain]** in the stubs, which implement the arguments and nothing behind them.

**Four things about the commands follow from your rule of 2026-11-19 and your answer of 2026-11-22 (§6.1).** The first
is my consequence of what you decided (§1). The second you decided on 2026-11-22 (§1). The third rests on decision 36,
so it is **[proposed]** and waits for your word. The fourth rests on decisions 38 and 35, which you accepted on
2026-11-21, and on your answer of 2026-11-22.

- **A deploy cannot conflict with a PATCH, so no command has a force flag.** `cohesion deploy`, which without
  `--escalate` is `dotnet run -- deploy`, sends the application PUT. The PUT undoes every override on the resources
  the document declares, whoever made it, and is never refused because of one. A deploy always writes
  `spec.artifacts`, so an image set through the API never survives a deploy.
- **No command has a gate for pipelines** (decided by you, 2026-11-22). A deploy that undoes a change made through the
  API is sent like every other deploy, and the pipeline stays green. I had proposed a flag of `cohesion deploy` that
  asked `what-if` first and sent nothing if any override would be undone. The card offered a pipeline that stops
  itself only in an option you did not choose, so that flag is not built (§1). The server never refuses a deploy
  because of an override, and now the CLI does not either. **[proposed]** The list that `cohesion deploy` prints does
  not mark a change that undid a PATCH (§6.1).
- **Going back to code is deploying the same document again** **[proposed]**. A deploy compares its document with the
  stored spec, never with the last deployed document, so the RM never skips a document because it equals the last one
  (§6.1). So running a pipeline again is not harmless to an override.
- **The commands that change one resource are the RM's, not the AppHost's.** `cohesion set <id> <path>=<value>` is a
  PATCH. `cohesion invoke <id> pause --until <time> --reason <text>` and `cohesion invoke <id> resume` set and lift a
  hold (§10.5). Who may run them, since 2026-11-21 (§10.6): `cohesion set` takes `{type}/write`, or Operator for an
  operable key, or the part that covers the path. A path that none of them covers is refused with `PathNotPermitted`,
  which names the permission it needs. `pause` takes Incident Responder, or a role that names the action.
  The answer of `cohesion set` says nothing about a later deploy undoing the change (decided by you, 2026-11-22; §1).
  **[proposed]** For a field its type marks one-way it still ends with "The next deploy of orders cannot undo this.
  Change the code to 100Gi." (§6.1, decisions 36 and 37).

### 11.2 What a whole AppHost looks like

This is BookStore's orders AppHost, whole. Every code line compiles against the stub surface in
[apphost-surface/](apphost-surface/), and the same file is
[declarative-preview/orders.sections.final.Program.cs](declarative-preview/orders.sections.final.Program.cs). The
comments are this document's, except the first line and the note about the JSON pointer. The role definition, the
setting `Checkout:MaxLines` and `OperableSettings` were added on 2026-11-21 (decisions 41 and 43).

```csharp
// The orders application: orders-db and orders-api, reached through the networking application's gateways.

using Assimalign.Cohesion.Fabric.Providers;                    // the one using (decision 24)

// The application and its target platforms: at least one, closed on this line (decision 23).
var app = CohesionApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.Kubernetes);

// What the environment supplies.
var paymentsHost = app.Environment.Parameter("paymentsHost");
var publicHost = app.Environment.Parameter("publicHost");

// What other applications own. Each application is named with its stand-in for local runs (decision 27).
var identityApp = app.Environment.Application("identity", localStandIn: Projects.BookStore_Identity_AppHost);
var platformApp = app.Environment.Application("platform", localStandIn: Projects.BookStore_Platform_AppHost);
var usersApp = app.Environment.Application("users", localStandIn: Projects.BookStore_Users_AppHost);
var networkingApp = app.Environment.Application("networking", localStandIn: Projects.BookStore_Networking_AppHost);

// Get declares nothing. Admission requires that each owner lists "orders" in AllowBind on the resource.
var identity = identityApp.IdentityHub.Get("identity");
var logs = platformApp.LogSpace.Get("logs");
var messages = platformApp.MessageHub.Get("messages");
var usersApi = usersApp.Web.Get("users-api");
var publicGateway = networkingApp.Networking.GetGateway("public");
var egressGateway = networkingApp.Networking.GetEgressGateway("egress");

// A role this application defines. It stands above the declarations that use it (§10.6).
var ordersDbKeeper = app.Authorization.AddRoleDefinition("orders-db-keeper", new()
{
    Description = "Operate orders-db and grow its volume.",
    BasedOn = Roles.Database.Operator,                // one predefined role. A custom role only adds to it
    Permissions = [Permissions.Database.StorageWrite],    // the storage part of the Database type (§7.1)
});

// What this application declares. A database: its port, volume, mount and placement are not written (§7.10).
var ordersDb = app.Database.Add<Projects.BookStore_Orders_Database>("orders-db", new()
{
    Storage = "50Gi",
    Size = Size.Large,                                // written because the type's default is medium
    BackupBeforeUpgrade = BackupPolicy.Required,
    Lock = ResourceLock.CannotDelete,                 // access to one resource is inside its declaration
    RoleAssignments = [new(ordersDbKeeper, Principal.Group("orders-dba"))],
});

// A web application. No Size line: the type's default, small, is right.
var ordersApi = app.Web.Add<Projects.BookStore_Orders_Api>("orders-api", new()
{
    Scale = Scale.Between(3, 10),                     // in process it runs one instance, by rule of the platform
    Settings = new()
    {
        ["ConnectionStrings:Orders"] = ordersDb.ConnectionSecret,     // an output is a property of the resource
        ["Users:Url"] = usersApi.Url,
        ["Messages:Endpoint"] = messages.Url,
        ["Payments:Host"] = paymentsHost,
        ["Authentication:Authority"] = identity.Issuer,
        ["Telemetry:Endpoint"] = logs.Url,
        ["Checkout:MaxLines"] = "50",                                 // a literal, and the application's own key
    },
    OperableSettings = ["Checkout:*"],                // the keys that on-call with Operator may change (§10.6)
    WorkloadHatch = new()                             // the one block that changes the predefined workload
    {
        Kubernetes = new()                            // only the Kubernetes driver reads this block
        {
            AutoscaleCpuPercent = 70,
            // In a JSON pointer ~1 is "/": the annotation is prometheus.io/scrape.
            AddToPodTemplate = new() { ["/metadata/annotations/prometheus.io~1scrape"] = "true" },
        },
    },
});

// Fabric resources: portable, and no program of Cohesion's runs for an exposure or an egress rule.
app.Networking.AddExposure("orders-public", new()
{
    Target = ordersApi,                               // no Ports: the ports the type marks as exposable
    Gateway = publicGateway,
    Host = publicHost,
    Path = "/api/orders",
    StripPrefix = true,
});

app.Networking.AddEgressRule("payments", new()
{
    From = ordersApi,
    Through = egressGateway,
    Host = paymentsHost,
    Port = 443,
});

// Virtual: Kubernetes' own object, so the line starts with the platform's name.
app.Kubernetes.AddNetworkPolicy("orders-api-ingress", new()
{
    AppliesTo = ordersApi,
    IngressOnlyFrom = [publicGateway],
});

// Access to the whole application.
app.Authorization.AddRoleAssignment(Roles.Operator, Principal.Group("orders-oncall"));

return await app.RunAsync(args);
```

- **What the file does not say is the point of it.** No port, probe, mount, node pool, CPU, memory or storage class is
  written. The `Database` and `WebApplication` types predefine them, and the environment places and sizes them
  (§7.10). `orders-api` is a `Cohesion.Web/applications` resource [proposed], a physical type. The
  `Cohesion.Workloads/workloads` resource its provider plans is its private child, the same fabric primitive as
  before, and no AppHost names it. **[Certain]** for the file, which compiles; **[Likely]** for the provider, which
  does not exist.
- **The service project changes nothing.** `BookStore.Orders.Api/Program.cs` is a plain Web program. There is no
  `AddResource(...)` and no platform verb; the kernel agent turns on from the environment.
- **Sections come from the packages that own the types:** `app.Database` from `Database.ResourceProvider`, `app.Web`
  from `Web.ResourceProvider`, `app.Networking` from fabric, everything that starts `app.Kubernetes` or is written
  `Kubernetes = new() { … }` from `Fabric.Kubernetes`. The same packages carry the validators the RM runs, so a
  document that emits cleanly is very likely to admit.
- **Cross-application references are declared, not bare path strings.** `app.Environment.Application` names the
  other application and what stands in for it locally, so `cohesion run` works without that application's RM. `Get`
  is reached through the section that owns the type, so the reference is checked like any other. The stand-in is the
  other application's AppHost, deployed to the same embedded RM; the first draft's `RunProject<T>()` could not stand
  in for a composite. The alternative, one shared local RM per machine that several AppHosts PUT into, is heavier and
  makes local runs depend on each other. **[Likely]**
- **The bind grant is not visible where it is used.** Nothing on a `Get` line says that the owner must list this
  application in `AllowBind`. Every blind reader lost half a point on exactly that question. A run prints one `reads`
  line per `Get` with what admission will require. **[Certain]**
- **`var x =` is written only when a later line reads `x`.** The exposure, the egress rule and the policy are
  statements with no variable. `Add` returns a resource that has outputs and nothing to set.
- **The role and the operable settings are new since 2026-11-21** (decisions 41 and 43, §10.6). `orders-db-keeper` is
  `Cohesion.Database Operator` plus the `storage` part. It is for the group that grows the volume at night and must
  not drop the database, and no predefined role says that: `Cohesion.Database Operator` does not hold `storage/write`.
  `Checkout:*` are the application's own keys, which on-call with Operator may now change. `Authentication:Authority`
  is not among them and could not be: its value is a reference, so it is wiring, and `Authentication` is a section the
  type reserves. What `OperableSettings` costs: a deploy of orders that lists a key changes what every holder of
  Operator on `orders-api` may write, the people whom the access file or a UI gave the role included. The names in
  §11 that came with the roles (`AddRoleDefinition`, `Permissions.<Area>`, `OperableSettings`, `--escalate` and the
  error codes) are mine and **[proposed]**. What they do is decided.

### 11.3 The local environment

- **One embedded RM per AppHost run,** with the same embedded SQL store as production under `.cohesion/local/`. The
  JSON store is gone.
- **A local run is a deploy** **[proposed]** (§6.1). `cohesion run` deploys the application's document and each
  stand-in's document to the embedded RM, and the store under `.cohesion/local/` outlives a run. So the local RM keeps
  a last deployed document for each of them, and a PATCH sent to the local API during a run is an override like any
  other. The next run undoes it: a change made through the local API does not survive the next run. A run of orders
  also undoes the overrides on identity, platform, users and networking, because it deploys their stand-ins. An
  override is a difference between spec and the document, never between declared and effective: `Scale.Between(3, 10)`
  running one instance in process is not an override.
- **The in-process drivers** run programs on threads and allocate loopback ports. Status says `isolation: none`, so
  nobody reads a green local run as proof of production behaviour.
- **One instance in process, by rule of the platform (decision 20).** Programs share one process and its statics, so
  a physical resource runs one instance locally, whatever `Scale` says. No line in an AppHost says so:
  `Scale = Scale.Between(3, 10)` runs once on your machine. Every local run prints the effective count of each
  physical resource and the reason, and status carries the reason. Before this revision the in-process view refused
  more than one replica of a program, and every scaled workload carried a line that set one. The uncomfortable part:
  the platform now answers a portable field, and the file does not mention it. Only the printed run does.
- **Two more rules of the same kind.** A gateway listens on loopback with a development certificate. A referenced
  application's stand-in is deployed to the same embedded RM. Neither has a line in the file. **[Likely]**
- **A stand-in is `localStandIn:` on `app.Environment.Application`** (decision 27): one per referenced application,
  required, and always that application's AppHost project.

  ```csharp
  var identityApp = app.Environment.Application("identity", localStandIn: Projects.BookStore_Identity_AppHost);
  var identity = identityApp.IdentityHub.Get("identity");
  ```

  The references then resolve to real local resources. A stand-in for one resource has no spelling. **[Guessing]**
  Nothing yet says how a stand-in's own stand-ins are deployed: orders names four applications, and two of those
  (platform and users) name identity again. Each application deployed once per run is the obvious rule, and nobody
  has designed it.
- **What cannot run locally is declared through a platform's section.** BookStore's `site-vpn` needs the host's
  network, which the in-process platform cannot give a thread. It is declared with `app.Kubernetes.VpnGateway.Add`,
  so the local view leaves it out and the exclusion report says so (decision 30).
- **A crash or `Environment.Exit` in any program takes the AppHost down.** Accepted for local; an embedded control
  plane is never offered for a non-local environment.
- **The `local-prodlike` profile** exercises the production-only paths that the default run skips: dedicated
  placement, loopback TLS signed by a generated CA, shared-secret store authentication, tier programs as child
  processes rather than threads, and real tier artifacts. Each area's CI runs it. **[Likely]**
- **Local RBAC:** the developer is Owner of `local`. That cannot catch a missing grant, so
  `what-if --env prod --as <principal>` exists for that (§7.5). A missing bind grant is different: the stand-in is
  the owner's own AppHost and carries its `AllowBind` lists, so a local run can check it. **[Guessing]** that it
  will; the stubs only print one `reads` line per `Get`. Roles are admitted and checked locally (§10.6), and a
  permission of a platform that the local RM does not serve is `Inapplicable`. A role that names a Sensitive action
  is refused with `RoleEscalation` in the local run too, because an Owner's request that does not ask for `escalate`
  is checked like any other. Any other `RoleEscalation` first shows in `what-if --env prod --as <the pipeline>`.

### 11.4 The AppHost surface (sections, decided 2026-11-18)

You read the first BookStore example and said: "I'm liking where the design is going but I feel we need a little
more simpliar API design. At first glance I don't know what comes first and what APIs belong to which section such
as networking or workloads and what platform they apply to." The first answer, the same day, was a callback builder.
It did not settle it. Your next message asked for something else: "a declarative coding design where Workloads are
predefined for given resource", like Bicep, with an escape hatch for the developer who wants more control. §7.10 is
the model that message asked for. This section is the surface on top of it: **sections**,
`app.<Provider>.Add…("name", new() { … })`. Since 2026-11-24 a second overload takes a callback, `options => { … }`,
and the project of a program is the verb's type argument. Both are your decisions of that day. That every verb that
declares has both overloads, and that the object overload takes the type argument too, is my reading and
**[proposed]**. "Two overloads" below says what they changed. §11.2 shows a whole file.

The compiled surface is in [apphost-surface/](apphost-surface/): the stub library, the six BookStore AppHosts, the
negative cases, the guards, and `SURFACE.md`, which is the reference for every spelling below. The counts of the
surface in this section are those of 2026-11-18, before the roles lines of 2026-11-21: code lines, characters,
negative cases, guard cases and getters. They are also from before the database that the identity AppHost declares
since the second revision of 2026-11-22. §0, points 8 and 9, and `SURFACE.md` §5 and §10 hold the counts as they are
now.

#### Two overloads (your decision of 2026-11-24)

You changed the surface twice that day (§1). In the morning you wrote: "For AppHost switch to functional declaration
for providers `app.<Provider>.Add("{name}", options => { });`" and "Default Providers packages to the following root
namespace `Assimalign.Cohesion.Fabric.Providers`. Probably should make this a rule as well." The surface took the
callback on every verb, and I reported that the compiler no longer checked what a declaration must hold. In the
afternoon you gave your reason for the callback, "My reasoning was in regards to being able to run logic in the
callback, which I foresee as a need eventually", proposed to keep both forms, and decided: "Okay I like this design!
Let's use it." Since then every verb that declares has two overloads, and the project of a program is the verb's
type argument in both; the reach to every verb and to the object overload is my reading, **[proposed]**. Every
AppHost listing in this document and five of the six BookStore AppHosts, in the surface and in the example, are
written in the object overload. The sixth, users, is written in the callback overload since your message of 16:03
UTC that day, "How about just update one zone with the callback to demo the two options." Which zone is my choice,
and `users-object/` in the surface keeps its object spelling. All six print the same run as before. In this document
the callback overload appears only where a passage is about it.

```csharp
var ordersDb = app.Database.Add<Projects.BookStore_Orders_Database>("orders-db", new()
{
    Storage = "50Gi",
    Size = Size.Large,
    BackupBeforeUpgrade = BackupPolicy.Required,
    Lock = ResourceLock.CannotDelete,
    RoleAssignments = [new(ordersDbKeeper, Principal.Group("orders-dba"))],
});
```

The callback overload of the same verb, with the logic you want room for. It is compiled in `spellings/Program.cs`
of the surface, where every verb is written in both overloads:

```csharp
string[] regions = ["eu", "us"];

var reportsWorker = app.Web.Add<Projects.BookStore_Reports_Api>("reports-worker", options =>
{
    var settings = new Settings { ["ConnectionStrings:Reports"] = reportsDb.ConnectionSecret };
    foreach (var region in regions)
    {
        settings[$"Regions:{region}:Enabled"] = "true";
    }
    options.Settings = settings;
    options.Scale = Scale.Between(2, regions.Length * 2);
    if (regions.Length > 1)
    {
        options.OperableSettings = ["Regions:*"];
    }
});
```

**What is yours and what is my reading.** Yours: two overloads, an object and a callback; the project as a type
argument; the root namespace of the provider packages. Mine and **[proposed]**, each waiting for your word:

- **The type argument is on both overloads.** I read "this design" as the pair my reply spelled. Your own sketch has
  no type argument on the object overload. With it on both, a project has one spelling.
- **Every verb that declares has both overloads,** not a provider's `Add` alone: `AddExposure`, `AddGateway`,
  `AddEgressGateway`, `AddEgressRule`, `AddVolume`, `AddWorkload`, `AddNetworkPolicy`, `AddPodDisruptionBudget`,
  `AddManifest`, Docker's `AddNetwork`, a vendor's verb and `AddRoleDefinition`.
- **What a type requires is an argument of the callback overload, before the callback.** You asked why these could
  not be type parameters like the project. A type argument names a type that exists before the AppHost compiles. A
  project has one, because the SDK generates a type for each referenced project. An exposure's target is a resource
  the same file declares a few lines above, so it is a variable, and a size, a host, a port and a description are
  values. So the callback overload takes each as an ordinary argument, which the compiler checks as strictly:
  `AddExposure(name, target, options => { … })`, `AddGateway(name, listeners, …)`, `AddEgressRule(name, from,
  through, host, port, …)`, `AddVolume(name, size, …)`, `AddNetworkPolicy(name, appliesTo, …)`, `AddManifest(name,
  file, …)`, `AddRoleDefinition(name, description, …)`. The callback can be left out where there is nothing more to
  say. I gave you that answer and you have not confirmed it.
- **The object overload carries `[OverloadResolutionPriority(1)]`.** Without it `new() { … }` is ambiguous between
  the two overloads (CS0121, compiled in a probe). With it, `new() { … }` after the name is always the declaration.
- **`Projects.X` is a type for a program and a value for an AppHost.** The generator writes a class for each
  referenced project that is a program, typed by the SDK it is built with. An AppHost project is no program to
  declare, so it stays a value and `localStandIn: Projects.BookStore_Identity_AppHost` keeps its spelling. A type
  that brings its own image has no type argument.
- **Only the argument of the verb has two forms.** A map, a list, a tier, the hatch and a platform block are written
  whole after `=`, as `new() { … }` or `[ … ]`, in both overloads, and the brace rule holds in both. The verb closes
  the declaration in both. And the application builder, the fabric areas and the platform packages declare in the
  namespace you named for the provider packages.

**What each overload checks. [Certain]**, each compiled. Where a line "throws", it throws when the AppHost runs,
with a sentence that says what to write.

| What | The object, `new() { … }` | The callback, `options => { … }` |
| --- | --- | --- |
| The project left out | CS0411, "The type arguments … cannot be inferred from the usage". It does not say that a project is what is missing | The same |
| A project of another area's SDK, an AppHost project, a type that is no project | CS0311; CS0426 for an AppHost project, which is a value | The same |
| A member the type requires left out: twelve members of nine types, such as an exposure's target, a gateway's listeners, a volume's size and a role definition's description | CS9035, which names the member | Does not compile either, because the value is an argument of the verb. A callback where the target belongs is CS1660 |
| A member written twice | CS1912 | Compiles. The second statement throws |
| What the verb took as an argument, written again in the callback | Cannot be written | Compiles. The statement throws |
| A bare `{` after the `=` of a map, a list, a tier, the hatch or a platform block | CS0619, with the sentence of the brace rule | As a statement of a callback, the compiler's syntax errors (CS1525 "Invalid expression term '{'", then CS1002), which do not say what to write. Inside a `new() { … }`, CS0619 as before |
| A declaration changed after the verb returned | Compiles. The write throws, and names the resource. Until 2026-11-23 it was CS8852 | Compiles. A write to options that a callback kept throws the same |
| An `async` callback | Cannot be written | Compiles. The verb throws on its line |

**What neither overload checks any more. [Certain]** Two things were the compiler's on 2026-11-23 and are not today.

- **A write after the verb.** The two overloads share one declaration type. A callback assigns with a statement,
  which needs a setter, so the members are no longer init-only and CS8852 is gone for the object too.
- **A project type written by hand.** A class that implements `IProject<WebApplication>` and names any path compiles
  and fits `app.Web.Add<…>`, whatever SDK builds the project at that path. `new("path")` for a project did not
  compile. A type argument is any type that meets the constraint, as in Aspire.

**What the type argument changed besides. [Certain]** Neither of these is a check that was lost.

- **The compiler's words for a missing project.** On 2026-11-23 a missing project was CS9035, which names `Project`.
  Today it is CS0411, "The type arguments … cannot be inferred from the usage", which asks for type arguments and
  does not say that a project is what is missing. A project of another area's SDK is CS0311, the long message that
  names the constraint.
- **A project in a variable.** A project is a type, so it cannot be kept in a variable or handed to a method (`var
  web = Projects.X;` is CS0119), and a helper that declares for several projects must be generic.

"When the AppHost runs" means every command of an AppHost: a local run, `emit`, `what-if` and `deploy`. Each runs
every declaration before it does anything else, so what throws on its line stops a deploy before it sends a byte. It
does not stop a build: a pipeline step that only compiles the AppHost does not find it, and a step that runs `emit`
does.

**What the callback allows that the object does not.** Statements between the members: a condition, a loop or a
local variable inside a callback compiles, and the document then depends on what the AppHost reads when it runs. The
object already allowed logic above the verb. Reuse: a callback kept in a variable declares several resources.
`async`: it compiles, and the verb refuses it on its line, because what it writes after its first `await` would be
lost. `SURFACE.md` section 0 has each, with the guard where there is one, and the numbers: 77 programs the compiler
refuses, where it refused 73 on 2026-11-23 and 70 with callbacks alone, and 193 guard cases, where there were 180
and then 189.

**The uncomfortable part first.**

- **[Certain] You chose this shape over the panel's recommendation.** The panel's chair recommended Bicep-like
  declarations and named sections the runner-up. You read the orders AppHost in the chair's shape and in sections,
  and chose sections. "How it was chosen" records both, and nothing below argues the choice again.
- **[Certain] It is still verbs on a builder.** `app.Database.Add("orders-db", new()` was one callback away from the
  builder you rejected, and since 2026-11-24 one of its two overloads has the callback: there the head of a
  statement differs from the rejected one by the verb's name and the type argument ("Two overloads" above). No name
  of a resource type is anywhere in the file: the only type a head names is the project. "How it was chosen" has the
  score that cost it.
- **[Certain] As delivered it was the easiest of the four to misuse.** The misuse lens scored it 4 of 10, last. Of
  the 19 misuse programs that compiled against it, 16 ran silently and two crashed with a NullReferenceException.
  Most of that is closed now. The price is four decisions that changed spellings of the file you chose, each yours
  to reverse (decisions 21, 25, 26 and 27). You reversed decision 26 on 2026-11-24.
- **[Certain] Nothing here runs anything.** The surface is a stub library: types that record declarations so that
  AppHosts compile. `RunAsync` prints the declarations and returns. There is no ResourceManager, no document and no
  stand-in behind it, and six of the provider packages it assumes do not exist.
- **[Certain] Every shape saved characters, and only sections saved many lines.** The six BookStore AppHosts went
  from 332 code lines to 259 and from 17734 characters to 10438. Every candidate shape predefines the workload, and
  over four programs every one came in 26 to 43 percent under the builder's 12723 characters. In lines the other
  three candidates saved 7 to 17 of the builder's 239, and sections saved 56 as delivered and 50 in the end (189).
  **[Likely]** So the characters are mostly the model's saving, and the lines are mostly the shape's.
- **[Certain] The reading test could not tell the shapes apart.** Blind readers scored 16 to 16.5 of 17 on every
  shape. The choice is a judgment, and it is yours.

#### The five reading rules

1. **A file reads top to bottom in one order:** the application and its target platforms, what the environment
   supplies, what other applications own, the roles this application defines, what this application declares, access
   to the whole application, and `RunAsync` last.

   ```csharp
   var app = CohesionApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.Kubernetes);
   return await app.RunAsync(args);
   ```

2. **Every statement starts at its owner.** `app.<Section>.Add…("name", new() { … })` declares a resource of that
   section's area in this application, with the project of a program in angle brackets after the verb.
   `otherApp.<Section>.Get…("name")` refers to one that another application owns. The call spells the resource id:
   `app.Networking.AddEgressRule("payments", …)` is `.../providers/Cohesion.Networking/egressRules/payments`.

   ```csharp
   var ordersDb = app.Database.Add<Projects.BookStore_Orders_Database>("orders-db", new()
   var publicGateway = networkingApp.Networking.GetGateway("public");
   ```

3. **A declaration applies on every target platform unless a platform's name is written.**
   `app.Kubernetes.Add<Type>` declares one of Kubernetes' own types. `app.Kubernetes.<Section>.Add` declares a
   portable type on Kubernetes only. `Kubernetes = new() { … }` inside a declaration is a block only the Kubernetes
   driver reads.

   ```csharp
   app.Kubernetes.AddNetworkPolicy("orders-api-ingress", new()
   app.Kubernetes.VpnGateway.Add<Projects.BookStore_Networking_VpnGateway>("site-vpn", new()
   ```

4. **What a declaration does not say, its type or the environment decided.** The one block that overrides them is
   named `WorkloadHatch` (§7.10).

   ```csharp
   Scale = Scale.Between(3, 10),
   WorkloadHatch = new()
   ```

5. **The one brace rule.** After `=` you write a value, `new() { … }` for a map or a block, or `[ … ]` for a list. A
   bare `{` after `=` never compiles.

   ```csharp
   Settings = new() { ["Federation:Upstream:Authority"] = corporateAuthority },
   AllowBind = ["platform", "users", "orders", "storefront"],
   ```

Your three questions, at a glance. What comes first: rule 1. Which area a declaration belongs to: rule 2, the word
after `app.`. Which platform it applies to: rule 3, and nowhere else.

**[Certain]** Of rule 1 the compiler enforces only that a line can read what is declared above it (CS0841). The rest
is a convention the six programs follow. In rule 2, a section with one type has the verb `Add` (`app.Web.Add`), and
a section with several types names the type in the verb (`app.Networking.AddExposure`). Every verb that declares
also has an overload that takes a callback where the object stands ("Two overloads" above). The six programs do not
use it, and the rules read the same in it.

| What | How it is written | What to know |
| --- | --- | --- |
| The application and its targets | `CohesionApplication.CreateBuilder("orders", Platforms.InProcess, Platforms.Kubernetes)` | At least one platform. The set is closed on this line |
| A value of the environment | `app.Environment.Parameter("publicHost")`, `app.Environment.Secret("sitePresharedKey")` | A secret fits a setting and nothing else. A size, a count, a port number and a path are literals |
| Another application | `app.Environment.Application("identity", localStandIn: Projects.BookStore_Identity_AppHost)` | The stand-in is required |
| A resource that application owns | `identityApp.IdentityHub.Get("identity")`, `networkingApp.Networking.GetGateway("public")` | Declares nothing. Admitted only if the owner granted bind |
| A physical resource | `app.Web.Add`, `app.Database.Add`, `app.IdentityHub.Add`, `app.LogSpace.Add`, `app.ConfigurationStore.Add`, `app.MessageHub.Add`, `app.Rezolvr.Add`, each as `Add<Projects.X>("name", new() { … })` | The project is the verb's type argument: required, and typed by the area's SDK |
| A fabric resource | `app.Networking.AddExposure`, `AddGateway`, `AddEgressGateway`, `AddEgressRule`; `app.Storage.AddVolume` | No project: no program of Cohesion's runs for it |
| A platform's own type | `app.Kubernetes.AddNetworkPolicy`, `AddPodDisruptionBudget`, `AddManifest` | Virtual, and on Kubernetes only |
| A portable type on one platform | `app.Kubernetes.VpnGateway.Add<Projects.BookStore_Networking_VpnGateway>("site-vpn", new() { … })` | The same declaration; only the start of the line differs |
| Count, size, disk | `Scale = 2`, `Scale = Scale.Between(3, 10)`, `Size = Size.Large`, `Storage = "50Gi"` | Written only where the type's default is wrong. BookStore writes every disk size, so that a later default cannot resize a database |
| Settings and outputs | `Settings = new() { ["ConnectionStrings:Orders"] = ordersDb.ConnectionSecret }` | An output is a property of the resource: `identity.Issuer`, `logs.Url`, `publicGateway.Address`. A manifest's is `publicTls.Output("secretName")` |
| Settings that on-call may change | `OperableSettings = ["Checkout:*"]` | Inside the declaration, for the application's own keys with literal values. A deploy that lists a key changes what every holder of Operator on that resource may write (§10.6) |
| Typed wiring | `Authority = identity.Issuer`, `TelemetryEndpoint = logs.Url` | Only where the type itself knows the key (the platform application's three stores) |
| A composite's tiers | `Web = new() { Scale = 2, Exposure = new() { Gateway = publicGateway, Host = identityHost } }`, `Store = new() { Storage = "20Gi", … }` | One resource to everyone else: a tier cannot be referenced. Since the second revision of 2026-11-22: this `Store` block configures a hub's private database, which a hub gets when it names no database |
| A hub on a database the application declares | `Store = new() { Database = identityDb }`, where `identityDb` is what `app.Database.Add<Projects.BookStore_Identity_Database>("identity-db", new() { … })` returned above | **[proposed]** (§8.5, decision 46). The hub has no store tier. Any other member in the same `Store` block is refused on its line, with the place to write it instead. BookStore's identity AppHost is written this way |
| A role this application defines | `app.Authorization.AddRoleDefinition("orders-db-keeper", new() { … })` | Above the declarations that use it. A description, an optional base (one predefined role) and permissions from `Permissions.<Area>` (§10.6) |
| Access to one resource | `Lock = ResourceLock.CannotDelete`, `RoleAssignments = [new(ordersDbKeeper, Principal.Group("orders-dba"))]`, `AllowBind = ["orders"]` | Inside the declaration. The role is a predefined one, such as `Roles.Database.Operator`, or one this file defines |
| Access to the application | `app.Authorization.AddRoleAssignment(Roles.Operator, Principal.Group("orders-oncall"))` | One statement near the end |
| The hatch | `WorkloadHatch = new() { Kubernetes = new() { AutoscaleCpuPercent = 70 } }` | On a physical resource only, and one per tier on a composite |
| A platform block on a fabric resource | `Kubernetes = new() { StaticAddress = dnsAddress }` | Directly on the declaration: there is no workload to hatch into |
| An add-only patch | `AddToPodTemplate = new() { ["/metadata/annotations/prometheus.io~1scrape"] = "true" }` | Inside the hatch's Kubernetes block. A path that has a typed field is refused with the field's name |
| The end of the file | `return await app.RunAsync(args);` | Its result is the process's exit code |

§7.3's tiers keep their meaning and are written in new places; §7.10 has the reasoning. T0 is a member of a
declaration, or the hatch's first reach. T1 is the hatch's platform block on a physical resource and a platform
block on a fabric one. T2 is `app.Kubernetes.Add<Type>`. T3a is `app.Kubernetes.AddManifest`. T3b is
`AddToPodTemplate`. The overlay is gone from the surface: its one use was the in-process rule of §11.3. The
composite's tiers (`Web`, `Store`) are a different use of the word and are unchanged.

The low-level `Workload` type is still there, under `app.Workloads`, for a program that is not a Cohesion area. It
predefines nothing, so the AppHost writes its ports, statefulness and mounts, and a platform block sits on the
declaration directly. No BookStore AppHost uses it. **[Certain]**

#### How it was chosen

**Four shapes, each compiled.** A panel wrote four candidate surfaces against one brief. Each predefines the workload
as §7.10 says, each rewrote four BookStore AppHosts (orders, networking, identity, platform) against its own stub
library, and each was measured with comments stripped.

| Surface | Code lines | Characters | Lines containing `Kubernetes` | `using` lines |
| --- | --- | --- | --- | --- |
| Builder (what the example had) | 239 | 12723 | 44 | 19 |
| A, spec records, `app.Add("x", new Database { ... })` | 232 | 8442 | 14 | 27 |
| B, resource classes, `app.Add(new Database("x") { ... })` | 224 | 9384 | 14 | 26 |
| C, sections, as the candidate was delivered | 183 | 7302 | 10 | 6 |
| D, Bicep-like with an ambient static | 222 | 9349 | 14 | 26 |
| The chair's synthesis of D (`new(app, ...)`, grafts) | 211 | 7499 | 10 | 4 |
| **The final sections surface** | **189** | **7354** | **10** | **4** |

**[Certain]** On 2026-11-18, over the four programs, the final surface was six lines longer than the candidate you
read, 189 against 183: `Project = …` was a line of its own in eight declarations, and the sizes that equal a default
were gone. Today, with the project as a type argument and with the roles lines of 2026-11-21 and the database lines
of 2026-11-22 in the count, the four measure 190 lines and 7726 characters. Over all six AppHosts the builder was
332 lines, 17734 characters, 59 lines containing `Kubernetes` and 30 `using` lines, and the final surface of
2026-11-18 was 259, 10438, 13 and 6. On 2026-11-18 the orders AppHost was the only program that grew, from 66 lines
to 67, and it has one resource the builder file did not have (the network policy). With the roles lines of
2026-11-21 it has 75 (§11.2). With the database it declares since the second revision of 2026-11-22, the identity
AppHost went from 28 lines to 30, and the six AppHosts then had 269 lines and 10900 characters. As callbacks, on the
morning of 2026-11-24, they had 273 and 11818. With the project as the verb's type argument since that afternoon
they have 257 and 10786 (§0, point 9).

**What the blind readers showed.** One reader per shape answered the same quiz from the code alone.

- **[Certain] The quiz does not separate the shapes.** All four scored 16 to 16.5 of 17.
- **[Certain] Every reader lost the same half point,** on "what must be true before this reference is admitted". The
  bind grant is not visible at the reference in any shape.
- **[Certain] Each reader then wrote a new `reports` AppHost by analogy.** A's and B's compiled first try. C's and D's
  failed on one line, the same line: a guessed raw patch for host network, with a `bool` where the patch took
  strings.
- **[Certain] Every reader reached for a raw patch instead of the typed `HostNetwork` field.** That is why a patch to
  a path with a typed field is now refused on the line with the field's name.

**How the three judges scored them,** each from 1 to 10 through one lens:

| Lens | A, spec records | B, resource classes | C, sections | D, Bicep-like |
| --- | --- | --- | --- | --- |
| The reader | 7 | 6.5 | 7.5 | 8 |
| The implementer | 7.5 | 5.5 | 6 | 5 |
| Misuse | 5 | 6 | 4 | 7 |

The reader's lens scored sections highest of the four on "less written" (9) and on "which area, which platform" (9),
and lowest on "declarative and Bicep-like" (5).

**What the panel recommended.** The chair chose D with its static removed,
`Database ordersDb = new(app, "orders-db") { … };`, and named sections the runner-up, "the alternative worth showing".
Its reasons, in short: you asked for declarations and said you like how Bicep does it, and D is the only file that
reads as a list of declarations, with one statement form for a resource, a parameter and another application's
resource. Sections did not win because its statements are verbs on a builder. The chair also noted that the builder's
statements already began with the section, so section heads alone had not answered your first question; what mixed
areas and platforms was inside the callbacks, and predefining the workload removes that in every shape.
[declarative-preview/orders.declarations.Program.cs](declarative-preview/orders.declarations.Program.cs) is the orders
AppHost in the chair's shape.

**What you chose.** You were shown the compiled orders AppHost in the chair's shape and in sections, and answered: "I
actually like the option C sections. I feel like `app.{Provider}.Add(..)` aligns with the design I want". That is
decision 16, and it is final.
[declarative-preview/orders.sections.Program.cs](declarative-preview/orders.sections.Program.cs) is the file you read.

- **What sections buys. [Certain]** It scored highest of the four on your two complaints, "less written" and "which
  area, which platform". With `new()` it was the least written of the shapes that were compiled, with one `using`
  line per file. The callback overload was not measured against the other shapes (`SURFACE.md` §12). The area and
  the platform are the first words of every declaration. A vendor can add verbs to `app.Kubernetes`, because a
  section is an extension member; a nested `Kubernetes.X` class, as in the other three shapes, is closed to third
  parties.
- **What sections costs. [Certain]** It reads least like Bicep of the four, and it was last on misuse resistance as
  delivered. "What it costs" below has the list that still holds.

**What changed between the file you chose and the final surface.** The final orders AppHost keeps that file's
statements, their order, and every name of a section and a verb. Four decisions changed its spellings, each for a
defect a judge proved, and you may want any of them back. `SURFACE.md` §8 lists every changed line. Three of the
four stand. The fourth, decision 26, you reversed on 2026-11-24: the project is the verb's type argument again, as
in the file you chose, and its row says what that brings back. The callback overload of the same day is not one of
the rows: it is not a defect that a judge proved, and "Two overloads" above has it.

| The file you chose | The final surface | The defect it closes | Decision |
| --- | --- | --- | --- |
| `Settings =` followed by a bare `{ … }`; `RoleAssignments = { { role, principal } }`; `IngressOnlyFrom = { publicGateway }`; `AddToPodTemplate = { [path] = "true" }` | `Settings = new() { … }`; `RoleAssignments = [new(role, principal)]`; `IngressOnlyFrom = [publicGateway]`; `AddToPodTemplate = new() { [path] = "true" }` | Two brace rules with four outcomes, two of them a NullReferenceException at run time | 25 |
| `app.Database.Add<Projects.BookStore_Orders_Database>("orders-db", new()` | The same again since 2026-11-24. Until 2026-11-23: `app.Database.Add("orders-db", new()` with `Project = Projects.BookStore_Orders_Database,` as the first property | What the property had closed, and what is open again: a head of up to 92 characters; a missing project is CS0411, "type arguments cannot be inferred"; a type that brings its own image has no type argument | 26, reversed by you on 2026-11-24 |
| `app.Environment.Application<Projects.BookStore_Identity_AppHost>("identity")` | `app.Environment.Application("identity", localStandIn: Projects.BookStore_Identity_AppHost)` | The type argument was the one thing a blind reader could not explain | 27 |
| `WorkloadOverride = new()` | `WorkloadHatch = new()` | Your word. The candidate needed a comment to announce the hatch | 21 |

Two smaller differences follow from decisions, not from defects: `orders-api` has no `Size` line because small is the
type's default, and the application-scope role is `Roles.Operator` (decision 29). The roles revision of 2026-11-21
added one statement and two lines to the orders file and changed one line, none of it from the file you chose: the
role definition `ordersDbKeeper`, which the `RoleAssignments` of `orders-db` now names, the setting
`Checkout:MaxLines`, and `OperableSettings` (decisions 41 and 43).

**[Certain]** A reader of the file you chose would also meet these differences outside the orders AppHost.
`CreateBuilder` needs at least one platform. Every member of a declaration is written once and cannot be read back or
changed after `Add`. The hatch no longer repeats `Scale` and `Settings`. An exposure's `Ports` are typed port names,
and an exposure with no `Ports` takes the ports its target's type marks as exposable, never every port. A composite
is not an exposure's target. The gateway class left the AppHost for the environment's `edge` class.
`app.VpnGateway.Add` throws and says to declare the resource through a platform's section. A malformed value, a
duplicate name or key, and an output or port name that does not exist throw on the line that wrote them.

**The second misuse pass.** After the surface was finished, an independent reviewer ported the misuse judge's 48
programs to the final spellings and wrote 26 new ones: 74 programs with 475 lines, 25 of them correct controls.
**[Certain]** for every number here; each is a count of compiled or executed programs.

| Before the fixes | Refused at compile time | Refused at the line | Ran silently | Crashed | Correct controls |
| --- | --- | --- | --- | --- | --- |
| By program (74), by its worst line | 40 | 13 | 20 | 1 | |
| By line (475) | 227 | 96 | 111 | 16 | 25 |

Of the 16 crashes, 15 were a NullReferenceException. After the fixes, as counted on 2026-11-18:

- The surface had 62 negative cases the compiler refuses, and 143 guard cases: 130 wrong lines that throw where they
  are written, each with a sentence saying what to write, and 13 invariants that hold.
- Of the reviewer's lines that had compiled and run, 20 are now compile errors and 86 now throw at the line. Two
  that threw are now compile errors.
- 31 still run: the reviewer's controls, three `RunAsync` argument lines that now return exit code 2, and the items
  declined with a reason, which "What an implementation needs" lists.

The fixes did not change one spelling of the six AppHosts. They added types an AppHost never names and several rules
this document did not state, marked [proposed] under "Open questions".

**The final blind read.** After the example was rewritten, one more reader was given the orders and networking
AppHosts of the example, comments included, and nothing else. **[Certain]** It scored 16.5 of 17 against the key. Its
last task was to write an AppHost for an application it had never seen, `reports`, by analogy alone: that program
compiled unchanged against the stubs and ran with exit code 0. The half point it lost was the network policy. It
listed the application's own program beside the gateway in `IngressOnlyFrom`, because nothing said that an exposure
does not open a policy. A comment in the orders AppHost and a sentence in `SURFACE.md` now say so. One reader is an
anecdote, not a measurement, and this one read the comments, which the readers of the panel did not.

#### Tried and rejected

**The callback builder of earlier the same day.** It was `app.<Provider>.Add<Type>("name", x => { … })`: one callback
per resource, with each platform setting on its own line inside the callback and a line per scaled workload to say
"one replica in process". The AppHost still wrote the workload itself: ports, mounts, node pool, requests and storage
class. It was more regular than the first example and not smaller: the six AppHosts went from 292 code lines to 332,
and blind readers scored 20 to 22 of 22 on every candidate of that round, so that quiz separated nothing either.
Your reaction rejected it on two counts it could not meet by respelling. You wanted the workload predefined, and it
kept the workload in every file. You wanted declarations, and it was callbacks. The `surface-alternatives/` folder
shows that surface and is evidence only.

That round rejected ideas whose reasons still hold for sections. **[Certain]** for the readers' and judges' findings
quoted.

| Idea | Why not | Now |
| --- | --- | --- |
| A target set derived from the platform words present in the file | Both readers who saw one guessed a Docker deploy would work | Written at `CreateBuilder` (decision 23) |
| The resource as the subject, `api.AddExposure(...)` | It removes the provider from the declaring call | Every statement starts at its owner (rule 2) |
| `new CohesionApplication(name) { ... }` | It breaks the `CreateBuilder` entry point every area shares | `CreateBuilder` stays. The chair's shape drops it |
| A fixed section order enforced by an analyzer | Dependency order wins anyway, and third-party sections have no place in it | Rule 1 is a convention |
| `Roles.Binder` in place of `AllowBind` | Assigned without a resource it grants `bind` on everything | `AllowBind = ["orders"]` on the resource |
| The stand-in as a type argument of the reference | The reader did not see it. A second blind reader, of the file you chose, could not explain it | `localStandIn:` (decision 27) |
| The project as a type argument of `Add` | A workload from an image then needs a second verb shape | `Project = Projects.X` until 2026-11-23 (decision 26). Back since 2026-11-24, by your decision: a workload has `AddWorkload<Projects.X>(name, …)` for a project and `Image = …` for an image |
| Access as one section at the end | A lock sits a screen away from what it locks | Inside the declaration (decision 22) |
| Implicit `using`s from provider packages | Cohesion's SDK sets `ImplicitUsings` to `disable`, so a missing `using` looks like a missing package | One namespace and one written `using` (decision 24) |
| A bare `Add` on a section named for its one type | A rule with exceptions, a verb that reads as "add into the database", and a rename when the section gains a type | **Adopted with sections**, against that finding. The three objections stand and are in "What it costs" |

**The other three shapes of the panel.**

| Shape | Outcome | The one reason |
| --- | --- | --- |
| A, spec records, `app.Add("x", new Database { ... })` | Lost | It answers "which platform" worst: the platform is a property in the body (`Only = Platform.Kubernetes`), and every reference is untyped, so an exposure whose target is a gateway compiles |
| B, resource classes, `app.Add(new Database("x") { ... })` | Lost | The class is both the declaration and the handle, so a resource that is constructed and never added still works as a reference. It is also the longest in characters |
| D, Bicep-like declarations, `Database ordersDb = new(app, "orders-db") { … };` | **The chair's recommendation, not chosen** | See below |

What D would have bought, so that the record is complete. **[Certain]** from the panel's compiled files and scores.

- A type name at the head of every statement, which is what makes a file read like Bicep, and compiler errors that
  name a type the author wrote.
- One statement form for a physical resource, a fabric resource, a platform's own object, a parameter and another
  application's resource.
- The highest score of the reader's lens (8) and of the misuse lens (7).

What it would have cost: 22 more code lines over four programs (211 against 189); an object that is both the
declaration and the handle; a hatch one level deeper; no `CreateBuilder`; and a platform prefix that is closed to a
vendor's types.

#### What an implementation needs

**[Certain]** unless marked: each item compiles in the stubs or was hit while building them. The stubs are one
assembly, so the package boundaries below are stated in the stub files and are not enforced by a compiler.

**How the stubs get the shape.**

- **Sections are C# 14 extension properties.** Each package declares one extension class in
  `Assimalign.Cohesion.Fabric.Providers`, with its section on the Fabric root's scope interface and its section on
  another application. `app` and every platform's section implement that interface, which is why
  `app.Kubernetes.Web` exists without a line of code in either package. Another application's section has `Get` and
  no `Add`. A platform package adds its section to `app`, and its block to each declaration and hatch type it
  extends.
- **The base resource classes are in the Fabric root** (a program, a volume, a network peer). Networking points at a
  program without referencing Workloads, so rule F4 (§12.1) holds on this surface. The open point the builder left
  there is closed.
- **No AppHost names an `InProcess` class,** so the name collision with `Assimalign.Cohesion.Fabric.InProcess` that
  §7.8 recorded is gone. `app.InProcess` and `Platforms.InProcess` are members.
- **A resource class is named for its section** (`Database`, `IdentityHub`). The builder stubs called them
  `DatabaseResource` and `IdentityHubResource`, because inside `Assimalign.Cohesion.*` the bare word binds to the
  area's namespace. The sections stubs declare both classes in `Assimalign.Cohesion.Fabric.Providers` and have no
  `Assimalign.Cohesion.Database` namespace, so the collision is untested. **[Likely]** An AppHost is safe, because
  it writes `var`, `new()` or a callback, and never names the class. Code in another `Assimalign.Cohesion.*`
  namespace that names one is still open.
- **A declaration is a write-only class.** A member that takes a value has a setter and no getter. Until 2026-11-23
  it was init-only. Since 2026-11-24 it has a plain setter, because a callback assigns with a statement, and the two
  overloads share the class. The setter records the write, so that a second write in one callback throws, and so
  does a write after the verb has closed the declaration. A member that takes a map, a list or a block has a getter
  that is an error to call (CS0619), and the error is the sentence of the brace rule. That costs 59 getters, as
  counted on 2026-11-18, that exist only to be an error. What a type requires is a `required` member, which the
  compiler checks in an object (CS9035); the callback overload takes it as an argument of the verb and sets it
  before the callback runs.
- **A platform block cannot be init-only.** An extension property cannot be `init` (CS9304), so `Kubernetes = new()
  { … }` is a set-only extension property whose setter throws once `Add` has returned.
- **The closure rule has three strengths.** It is a compile error for a platform's own types: a Kubernetes-only
  output or resource does not convert to a portable member. It is a throw on the line for a portable type declared
  through a platform's section. It is an emit check for the rest. Emit is the guarantee; the compile error is a
  convenience.
- **The merged contracts are untouched.** Where an AppHost needs a tighter type than a merged one, the tighter type
  is [proposed] in `Assimalign.Cohesion.Fabric.Providers`: a platform only a platform package can make, and a
  portable value that remembers the resource an output came from. An AppHost never writes their names.
- **A reference has no text while the AppHost runs.** A parameter, a secret and an output do not convert to `string`,
  and text built from one throws on the line. So an AppHost cannot compose `https://` plus an output plus a path: it
  passes the reference alone, and the program builds the text from its own settings.
- **A hub names its database with the value that `app.Database.Add` returned** **[proposed]** (§8.5, decision 46;
  added with the second revision of 2026-11-22). `Store.Database` takes a `Database` and nothing else. The compiler
  refuses a low-level workload there, and an output of the database such as its connection secret (CS0029, with the
  two type names and no sentence). It refuses a hub written above the database it names (CS0841). `Database = …`
  directly on the hub's declaration, outside `Store`, is CS0619 with the sentence "A hub names its database inside
  its Store block: write Store = new() { Database = ... } with what app.Database.Add returned. A hub that names no
  database gets a private one." A `Store` block that names a database and sets another member throws on its line
  and says where the member belongs: §8.5 has the message.

**Refused at emit, and not in the stubs.** Emit runs each provider's `Validate` and the document checks in the
AppHost process. **[Likely]**

- The closure rule for every reference in the document, including a resource of another application that its owner
  declared for one platform.
- `FieldOwnedByType`: the hatch's line checks repeated on the document, and a setting whose key the type itself sets
  (`Authentication:Authority` on a store that has `Authority`).
- What needs more than one file: a stand-in whose AppHost declares another application's name, and a route that
  another file of the same application already holds.
- The full list of patch paths the driver renders, derived from what it renders.
- One complete view per target platform, with no reference into a resource that view leaves out.
- A field the platform can only emulate, where the environment's policy denies emulation.
- A manifest's file exists and holds one object, and its `Values` pointers resolve. Unknown fields are fatal.
- A hub's store, checked again on the document [proposed], because a document can be written by hand: the hub
  provider's `Validate` refuses `spec.tiers.store.database` beside any other field of the store tier (§8.5,
  decision 46).

**Refused at admission, by the environment's ResourceManager.** **[Likely]**

- The owner of every resource read with `Get` granted `bind` to this application, and the resource exists with that
  type. A grant revoked later sets `DependenciesReady=False` with `BindRevoked`.
- Every parameter and secret that the environment's platform's view of the document reads exists. A name that only
  another platform's block or resource reads is not asked for [proposed]: BookStore's local environment leaves out
  three parameters and one secret that only the networking application's Kubernetes resources read.
- Every size and class the document uses exists in the environment's `placement`.
- `policy.patches`, `policy.rawManifests`, `policy.rawKinds` and `policy.emulation`.
- `policy.privileged.allow` lists the application of a type that needs the host's network, and of a hatch that
  writes `HostNetwork` or `Capabilities` [proposed].
- Role assignments (the subset rule at assignment, principals resolve), locks, and routes that another application
  already holds.
- Since 2026-11-21: each line rule for a role definition and for `OperableSettings`, checked again on the document,
  because a document can be written by hand. Then `RoleEscalation`, `RolePermissionUnknown` and `RoleNotFound`
  (§10.6).
- `AllowBind` names an application that exists.
- A stateful type exposed with `Visibility = Public` [proposed], unless the environment's policy allows it.
- A web tier above one instance on a type that is not yet stateless (`PrimaryNotScalable`).
- A document that adds or removes the database of a hub whose data is initialized, or names another database for it
  (`PlacementImmutable`, rule R2 of §8.11) [proposed]. A hub keeps the form it had at its first deploy, private or
  declared, also while it holds no user: you decided that lock on 2026-11-22 (decision card, "Yes, locked at first
  deploy"; §1), and the code, the moment and the refusal of another database stay [proposed] (§8.2, decision 46).
- Resources of one application that read each other in a circle [proposed], because each would wait for the other
  for ever (§6.2, decision 47). You decided the order itself on 2026-11-23, and the card did not speak of a cycle.
- The platform is one of the application's target platforms.

**Still open in the stubs,** grouped by who must close it.

- **Analyzers.** Five things compile today that only an analyzer can refuse: a declaration that is constructed,
  names no resource and never reaches an `Add` verb (it is dropped silently); `app.RunAsync(args);` without
  `return await`, which loses the exit code; a second `CreateBuilder` whose application is never emitted; two
  vendors' packages with one section name, which should be reported at the package reference; and a hand-written
  call to the factories meant for the generator and the packages. A sixth is a matter of wording: a value read back
  is CS0154 and brackets for a block are CS9174, in the compiler's own words and not in a sentence of the rule.
- **The generator.** The `Projects` class is written by hand in the stubs. `Sdk.Application` must generate it, with
  a nested type for each referenced program and a value for each referenced AppHost project, and every `Sdk.<Area>`
  must state its resource type so that a project's type can be typed by kind. A stand-in that is another
  application's AppHost project compiles, because the generator does not know which application a project declares;
  the local run refuses it when the names differ.
- **Serialization.** `Add` does not serialize. Each type needs one hand-written projection from its write-only
  declaration to its spec record, and a source-generated `JsonTypeInfo` passed into the root (AOT). Sealing the
  declaration at `Add` stays: it is what makes a late write throw instead of being ignored.
- **Stand-ins.** `localStandIn:` is recorded and never run. Deploying it needs a seam in the Fabric root and an
  implementation in the SDK, because the root may not reference the embedded ResourceManager (COHLIB001).
  **[Guessing]** It also needs an AppHost-to-AppHost project reference that does not load the other assembly: two
  AppHosts both define `Program` and `Projects`.
- **The drivers.** The field-by-field merge of the hatch with what the type predefines is shown for one block and
  must be the same rule in every driver. The list of patch paths a driver owns is written by hand in the stubs and
  must be derived from what the driver renders. Probes and update strategies are stated in comments only. Sizes and
  classes are labels that nothing resolves. The in-process rules are a printed phrase.
- **What only another file or the environment can tell.** A resource read with `Get` under the wrong type, an
  `AllowBind` name that is no application's, and a second route, policy or budget declared in another file are all
  accepted by the stubs.
- **A hub's database** (second revision of 2026-11-22). Four things compile and run in the stubs. Any database fits
  `Store.Database`, one whose program never calls the hub's package included: the stub cannot know what a database's
  program declares, and what catches it is the hub's check at start (§8, decision 46). Two hubs may name one
  database, although a SQL database holds one schema. A hub may name a database read with `Get` from another
  application. And adding or removing `Store.Database` on a hub that exists compiles on every run, because the stubs
  know no last deployed document: admission refuses it. The second and the third are open questions of §15.

**The merged fabric contracts grow.** The stubs add what the merged records lack, and all of it is additive.
**[Certain]** from the stubs; §7.10 has the reasons.

- `ExposureSpec`: several ports, or "the ports the type marks as exposable", and a gateway, a host and a path.
- `FabricRef`: the owning application, for a reference into another application.
- `WorkloadPort`: a protocol. `WorkloadSpec`: a class, a size and an instance range.
- `WorkloadSpec` again: what a type needs from a platform, the host's network and capabilities, said portably
  [proposed]. The driver maps it and `policy.privileged` gates it. Without it the VpnGateway provider would hold
  Kubernetes code, which §7.1 forbids for a service provider.
- `VolumeSpec`: a reclaim policy. Networking: `gateways`, `egressGateways` and `egressRules`.
- Reference forms for a parameter and a secret, which the stubs write as `Cohesion.Environments/parameters/x` and
  `Cohesion.Environments/secrets/x` [proposed].
- The environment: `placement.classes`, `placement.sizes` and `policy.privileged`.
- Six provider packages that do not exist: Web, LogSpace, ConfigurationStore, MessageHub, Rezolvr and VpnGateway.

#### What it costs

**The shape.** These hold after every change above. Each is one the candidate's own cost list or a judge named, but
for the two bullets on the two overloads and on the type argument, which came on 2026-11-24. **[Certain]**

- **It is still verbs on a builder,** and at first glance a section head reads like the rejected surface.
- **`new()` and the callback hide the type.** A compiler error names a type the author never wrote
  (`WebApplicationDeclaration.Settings`). Keeping an object or a callback in a variable needs that name
  (`Action<WebApplicationDeclaration>`). Each verb can have one declaration type for ever: with a second one, `new()
  { … }` is ambiguous whenever its members fit both types, and an empty one always.
- **Two shapes of verb.** `app.Web.Add` for a section with one type, `app.Networking.AddExposure` for a section with
  several. `app.Web.Add` does not say what is added; the section does. The builder round rejected the bare `Add` for
  that, and for the rename when a section gains a second type. Both objections stand. The low-level `app.Workloads`
  section still names its type in its verbs in the stubs, which is one more exception to settle.
- **A platform's own type and a portable type on one platform differ by one dot:** `app.Kubernetes.AddNetworkPolicy`
  and `app.Kubernetes.VpnGateway.Add`. Completion on `app.Kubernetes.` lists every portable section.
- **Declarations are write-only.** No `with` templates and no reading a declaration back. Since 2026-11-24 a
  callback can build one in steps, which an object cannot. Reuse is a method that returns a new object, a callback
  kept in a variable, or a method that a callback calls with its options.
- **Two overloads are two spellings of everything, and they are not checked alike** (2026-11-24). Every verb that
  declares is documented, compiled and tested twice. The object overload has the compiler's checks of 2026-11-23
  less two: a write after `Add` compiles and is refused when the AppHost runs, because a callback needs a setter
  where the object had `init`, and a project type written by hand compiles. In the callback overload a member
  written twice is found the same way. A callback is also code: it can decide what it declares, and nothing in the
  shape of a file shows that it does. And `new() { … }` after the name is always the declaration, so a gateway's
  listeners written that way in the callback overload need a callback after them (§0, points 24 and 25).
- **The project is a type argument** (2026-11-24, your decision, which reverses decision 26). The head of a
  program's declaration is up to 92 characters. A project is a type, so it cannot be kept in a variable or handed to
  a method. An AppHost project stays a value for `localStandIn:`, so the generated `Projects` class holds types and
  values side by side. A type that brings its own image has no type argument. A missing project is CS0411, which
  does not say that a project is what is missing, and a project type written by hand compiles (§0, point 25).
- **A write to a platform block after `Add` is refused when it runs,** not when it compiles.
- **Nothing is composed in the AppHost.** A URL made of an output and a path is the program's job now. A count, a
  size, a port number and a path are literals, so the document carries one instance count for every environment.
- **Sections share one flat space on `app`, in one namespace.** Two vendors with one section name collide where the
  section is used, with no `using` to separate them (CS9339).
- **A package author writes more than in any other shape:** a resource class, a declaration class, what the type
  predefines, an extension class with a section on `app` and on another application, a `Roles` extension, and in
  each platform package one extension property per declaration or hatch type it extends (eight in the Kubernetes
  stub). Since 2026-11-21 a provider's author also lists the type's operable settings, reserved sections and parts,
  marks its actions with `Operate` and `PatchesSpec`, and writes out its roles (§7.1). `Permissions.<Area>` is
  generated from those attributes.
- **The resource class `WebApplication` shares its name with `Web.Hosting`'s runtime class.** An AppHost writes
  neither name; documentation and compiler errors write both.

**The model.** §7.10 lists ten costs of predefined workloads, and they hold under any shape. Six are a provider per
area, the growth of the merged records, sizes coarser than a number, values a reader cannot see, the predefined roles,
and a class that places things that are not workloads. The other four are one instance in process, the narrower
hatch, the privileged type and the three [proposed] rules. Three of the ten show in the files of this section.
**[Certain]**

- **Platform rules are invisible in the file.** A reader who sees `Scale.Between(3, 10)` expects three local
  instances. Only the printed run says one.
- **The bind grant is invisible at the reference,** and `AllowBind` takes names as strings, so a typo is found at
  admission.
- **Three sizes changed what BookStore asks for.** `storefront` and `messages` request more than they did, and five
  more resources gain a request or a limit they did not have. An exact request leaves the paved road through the
  hatch.

#### Open questions

They are decisions 16 to 32 in §15. Decision 16 is made. What is not settled by one of them:

- **Three rules the surface added to close misuse holes, each [proposed] and waiting for your word.** A declaration
  acts only on this application's own resources: an exposure's `Target`, an egress rule's `From` and a policy's or a
  budget's `AppliesTo` cannot be a resource read with `Get`. A low-level workload's project is built with no area's
  SDK. A patch cannot give a pod privilege (`PatchTouchesPrivilege`): the host's namespaces, a security context, a
  service account.
- **Smaller [proposed] rules of the same pass.** One network policy per direction of a program and one disruption
  budget per program. A budget's `MinAvailable` is below the program's smallest instance count. A role of one area
  fits only a resource of that area. Two programs of one application cannot share a name. A parameter and a secret
  share one name table. `AllowBind` exists only on a type another application can read with `Get`.
- **[proposed] names the surface invented:** the resource type ids of the six new physical types and of four types
  that run no program (`Cohesion.Web/applications` and the others in `SURFACE.md`), `ResourceLock.ReadOnly`,
  `Principal.User`, the marks that say which ports a type lets an exposure take, and the name rule for applications
  and resources (lowercase letters, digits and hyphens, at most 63 characters).
- **May a database be exposed publicly?** `Visibility = ExposureVisibility.Public` on a database's exposure compiles
  and runs. The surface proposes an environment policy that refuses it at admission unless allowed. The alternative
  is to refuse it on the line. **[Guessing]** which you want; the word is explicit in the file either way.
- **Is `IngressOnlyFrom = []` a mistake or a statement?** It means "refuse every source". The misuse reviewer read it
  as a slip. The surface keeps it as written.
- **Per-environment counts.** A count is a literal, so staging and production get the same `Scale`. A parameter in
  `Scale` would change that. The builder surface let a fixed count come from a parameter, so this is a loss, and
  BookStore does not feel it.
- **May a type's default change inside one `apiVersion`?** If it may, a redeploy changes a resource that no file
  changed. Disk sizes are written in every BookStore AppHost for that reason, even where they equal the default.
  [proposed] My recommended answer is no: a type's default is fixed for an `apiVersion`, and a new default takes a
  new `apiVersion`. The reason is your rule of 2026-11-19. A field the document leaves out goes back to its default
  at every deploy (§6.1), so the default has to be the same value on every deploy of the same document. It stays
  yours to decide, as part of decision 39.
- **What a type requires, as an argument of the callback overload** (2026-11-24). The surface has it since the
  afternoon of that day: `app.Networking.AddExposure("orders-public", ordersApi, options => { … })`, and an egress
  rule takes four such arguments before its callback. It is my spelling and **[proposed]**. You asked whether these
  could be type parameters like the project. My answer is no, because a type argument names a type that exists
  before the AppHost compiles ("Two overloads" above), and you have not confirmed it. The alternative that keeps the
  callback overload free of arguments is to check them when the AppHost runs, which is what the morning's surface
  did.
- **Does every declaring verb have both overloads, is the type argument on both, and does everything an AppHost
  names share the provider packages' namespace?** All three are my reading of your sentences of 2026-11-24, which
  spoke of a provider's `Add`, sketched the type argument on the callback overload alone, and named provider
  packages (§1). The surface is written on a yes to all three.
- **Stand-ins of stand-ins** (§11.3), and a stand-in for one resource, which has no spelling. BookStore needs
  neither.
- **The verb of the low-level section.** Rule 2 says a one-type section has `Add`; the stubs make `app.Workloads` an
  exception. Either the rule gains the exception or the verb loses the type.
- **Which parameters must an environment have?** [proposed] Admission asks an environment only for the names its
  platform's view of the document reads. The alternative is that every environment supplies every name, and a local
  environment then carries values that nothing in it reads. The example's `local.jsonc` relies on the first.
- **A hub's database** (second revision of 2026-11-22). The questions that the declared form raised for this
  surface are at the end of §15: an AppHost word for a hub that brings its own store, where durability and the
  buffer pool of a declared database are written, a hub and its database in two applications, and two hubs that
  name one database.

---

## 12. Build and rule impact

### 12.1 New root: `fabric/`

| Item | Change |
| --- | --- |
| `build/Targets/Build.References.Projects.targets` | Index `fabric\**`. Today it indexes only `libraries\**` and `resources\**` (line 50). **[Certain]** |
| `fabric/Directory.Build.props`, solutions, CI workflow, `CohesionPackaging.psm1`, `docs/fabric/` | New, following the `libraries/` pattern |
| `.claude/rules/fabric.md` | New rule file with F1 to F5 |

| Rule | Says | Enforced by |
| --- | --- | --- |
| **F1** | `fabric/` never references `resources/`; it may reference `libraries/` | COHLIB001, extended to `fabric/**` |
| **F2** | `fabric/` holds no platform client and no out-of-process driver; only the in-process platform | Review, plus a package-name check |
| **F3** | Inside `resources/`, only `ResourceManager.Hosting` and `<Area>.ResourceProvider` may resolve a `fabric/**` assembly | **COHRES005**, new, two-layer like COHRES001 |
| **F4** | Fabric areas do not reference each other; they meet through `$ref`. The typed reference members of §11.4 keep the rule: the base resource classes are in the Fabric root, so Networking points at a program without referencing Workloads | Build rule in `fabric/` |
| **F5** | A platform contract package never references a platform client | COHPLT rule in cohesion-platforms |
| (no letter) | An `<Area>.ResourceProvider` resolves no `Hosting*` assembly and not its own area root (it shares the topology file through `CohesionSharedSource`) | **COHRES006**, new |

COHRES003 is deleted with the Gateway assemblies. COHRES001, 002 and 004 are unchanged: `IdentityHub.Hosting` taking
the Database private pair is a cross-area reference from a hosting module, which they do not govern. **[Certain]**

**The hub's database package (second revision of 2026-11-22)** **[proposed]**. One library is new under
`resources/IdentityHub/`: `Assimalign.Cohesion.IdentityHub.Sql.Schema`, which is the store design document's advisory
name. It declares identity's schema on `Database.Sql.Schema` and ships the extension that a database's program calls
(§8.1). No build rule changes for it. What it references, and who references it:

- **It references `Database.Sql`, and never `IdentityHub.Hosting`.** Its extension takes that package's engine
  builder, so the reference is public. A Database program that calls the package therefore does not pull in the
  hub's runtime, and COHRES001 holds. COHRES004 holds too, because the package resolves no `Hosting*` library
  through that reference: **[Certain]** `Database.Sql` does not reference `Database.Hosting`, and as a feature
  library of the Database area it is under COHRES004 itself.
- **`IdentityHub.Hosting` references it.** For the private database the hub's store service calls the package's
  extension where it used to build the schema itself (§8.4). Since 2026-11-23 the reference would serve a declared
  database too: the hub's SQL data layer reads the name of the database it connects to from the package, if the
  package keeps that name in one place as §8.4 proposes. That is a reference from a hosting module to a library of
  its own area, which COHRES002 allows. It is a private reference, because the package's public surface shows a
  Database type, and it travels with the Database private pair of the sentence above. The package is a private
  member of every framework that carries `IdentityHub.Hosting`, `App.ResourceManager` included (§5.1).
- **The developer's Database project references it, for a declared database.** By a package reference, which you
  confirmed on 2026-11-24 (open-points document, "Yes, package reference would be the expected design."; §1). Until
  then it was a guess. `App.Database` is the Database area's framework and cannot carry a library of the IdentityHub
  area, so the SDK does not bring the package, and the project names it at the Cohesion version.
- **It ships like every library:** the IdentityHub area's solution, its CI matrix and `CohesionPackaging.psm1`.
- **One trap in `Sdk.Database`.** **[Likely]** Its schema extractor reads schema declarations from the project's own
  source. A Database project whose only database is the hub's has none, so it gets no schema artifact for that
  database, and with `CohesionDatabaseProject=true` it fails `COHDBSDK101`. The extractor has to count a schema that
  a referenced package declares, or such a project has to be exempt.

### 12.2 Rule documents to rewrite (in the removal's commits)

- **`resource-areas.md`:**
  - delete every `<Area>.Hosting.ApplicationModel` section and the COHRES001 name sanction;
  - rewrite "The resource instance is the SDK consumer's project": no `AddResource`; managed means the kernel agent
    found `COHESION_CONTROL_PLANE_ENDPOINT`;
  - replace "not a generated entry point or a framework-owned apphost". **This line waited for row 9 of §15, and it
    waits no longer.** You decided that row on 2026-11-23 (decision card, "SDK builds it at publish"; §1), and the
    card named this change as a cost: "a rewritten rule on generated entry points". So the line goes with the
    removal that decision 1 released, as the rest of this list does, and so do the two tier items of
    `build-system.md` below. The replacement text is mine and **[proposed]**. It is the smaller form of 2026-11-22
    and speaks of a hub's private database only, as your card did: the primary program is the consumer's Program.cs;
    a hub's private database runs a framework-owned tier entry through an SDK-generated program; and a database that
    an application declares for a hub is the consumer's own Database project, whose program calls the hub's database
    package. The wider wording this bullet had before, for any private tier, does not go with it: no card spoke of
    another type's tier;
  - add `<Area>.ResourceProvider` to "What every area is expected to provide". It is no longer optional for an area
    an AppHost can declare (decision 18);
  - the App kernel carries the agent instead of `ApplicationModel.Hosting`.
- **`web-area.md`:** drop the `Web.Hosting.ApplicationModel` sanction.
- **`build-system.md`:** add `CohesionTierEntry` and `CohesionPublishTiers`, and what `Sdk.Application` generates
  (§12.4). **The two tier items waited** with the line of `resource-areas.md` above, and they wait no longer: they
  are how the SDK builds the private database's program (§8.9). That the SDK builds it you decided on 2026-11-23
  (row 9 of §15). How it does is mine, and their names are **[proposed]**. What the entry says about when
  `CohesionPublishTiers` runs follows the open question of §15 on a hub that names a database. What
  `Sdk.Application` generates never waited.
- **`general-rules.md`:** one more case in the sentence on what a project pins as `RootNamespace`: a provider
  package pins `Assimalign.Cohesion.Fabric.Providers`. You wrote on 2026-11-24 that this should probably be a rule
  (decision 24, §12.4).
- **cohesion-platforms `platform-areas.md`:** a platform becomes a package set (contract plus drivers), not a
  gateway/instance pair. COHPLT001 changes accordingly; the AOT posture follows decision 7.

### 12.3 Runtime contract, generators, SDKs

- **Core `AppEnvironment.Variables`:** remove `GATEWAY`, `MANIFEST_ENDPOINT`, `DEPLOYMENT` and
  `APPLICATION_TRUST_KEY`. **Keep and repurpose** `CONTROL_PLANE_ENDPOINT`, `BOOTSTRAP_TOKEN_PATH` and
  `TRUST_BUNDLE_PATH` for the agent, and `RESOURCE` for the full id. Add `PLATFORM`, `TIER`, `REVISION` and the
  `COHESION_TIER_*` builders. `docs/RUNTIME_CONTRACT.md` and `RuntimeContractTests` change in the same commit.
  **[Certain that the test pins the doc row by row]** (The removal inventory's C3 row is adjusted to match.)
- **Generators:** `InProcessProgramBridgeGenerator` becomes `ProgramBridgeGenerator`, emitting `RunTierAsync(tier,
  args)` with one case per `CohesionTierEntry`; COHTIER0001 when an entry does not resolve to `public static
  Task<int>(string[])`. The COHAPM0001-0003 generators go. A catalog generator in the RM composition builds the
  action set from provider attributes. Since 2026-11-21 it also emits the table from a permission's name to its bit,
  the table from a spec path to its part and the operable keys each provider lists, and into
  `Assimalign.Cohesion.Fabric.Providers` it emits `Permissions.<Area>`, so a role resolves by lookup at admission
  with no reflection (§10.6). The names in §12 that came with the roles are mine and **[proposed]**. What they do is
  decided.
- **SDKs:** `Sdk.Gateway` goes; `Sdk.Application` and `Sdk.ResourceManager` arrive. The SDK pin task, its tests,
  templates and `global.json` pins change together (removal cluster C2). `fixtures/SdkSmoke` must show a
  package-only consumer publishing a program and a tier artifact.

### 12.4 What the sections surface adds (2026-11-18)

**[Certain] None of this exists.** The stubs prove that the shape compiles. Every package, generator and analyzer
below is still to be written, and the stubs are one assembly, so no build rule has been tried against them.

| Item | Change | Cost or open point |
| --- | --- | --- |
| One namespace, `Assimalign.Cohesion.Fabric.Providers` (decision 24). You named it on 2026-11-24 for the provider packages and wrote "Probably should make this a rule as well." | A provider package pins that namespace as its `RootNamespace` and declares all of its code there: its extension class, its declaration and resource classes, its blocks, its enums, its roles, and its validators and `Plan` as well. Until 2026-11-24 this row kept the package's `RootNamespace` at its assembly name and moved only the files an AppHost names. [proposed] The application builder's package and the platform packages declare their AppHost types there too | The rule is not written. It is one more case in the sentence of `general-rules.md` that says what a project pins: COHNS001 itself fails only a project that pins no root namespace. **[Certain]** for the rule's text on main. A package that is not a provider package needs the same pin, or an exception for the files that an AppHost names. A provider's internal types then share a namespace with every other provider's, so an internal name needs its area in it. Two packages with one type name or one section name collide, and no `using` can separate them |
| Provider packages, `Assimalign.Cohesion.<Area>.ResourceProvider` under `resources/<Area>/` (decision 18) | Six that BookStore needs do not exist: Web, LogSpace, ConfigurationStore, MessageHub, Rezolvr and VpnGateway. Database's and IdentityHub's were already planned (§7.8, §8). Each ships a resource class, a declaration class, what the type predefines, its sections, its roles, its spec, `Validate` and `Plan`. Since 2026-11-21 each also declares its operable settings and reserved sections (`OperableSetting`), its parts (`ResourcePart`), `Operate` and `PatchesSpec` on its actions, and its roles written out (§7.1, §10.6) | The repository has eighteen areas. Every package joins its area's solution, CI matrix and `CohesionPackaging.psm1`, and is compiled into every RM whose environment uses the type (decision 6). **[Guessing]** The stubs place Rezolvr and VpnGateway under `resources/`; whether both are areas with an SDK today was not checked |
| What a provider package references | The Fabric root and Workloads; Storage too when the type is stateful; IdentityHub's also Networking, for its web tier's exposure. **[proposed]** Since the second revision of 2026-11-22 IdentityHub's also references `Database.ResourceProvider`, for the type of `Store.Database` (§8.5, decision 46). Rules F3 and COHRES006 hold as written | Stated in the stub files, not enforced by a compiler. The reference to the Database provider is the first from one area's provider package to another's, and no rule names it yet |
| `Sdk.Application` generates the `Projects` class | A nested type per referenced program, typed by the SDK that project is built with (a web project, a database project and, [proposed], a plain workload for a project of no Cohesion SDK), and a value per referenced AppHost project, for a stand-in | Every `Sdk.<Area>` must state its resource type so that the generator can type the project. The factory the generated code calls must not be callable from an AppHost. **[Guessing]** A stand-in needs an AppHost-to-AppHost reference that does not load the other assembly |
| `Sdk.Application` runs the AppHost | The implementation of the seam that deploys a stand-in to the embedded RM lives in the SDK, because the Fabric root may not reference the embedded RM (COHLIB001). The project template writes `return await app.RunAsync(args);` | **[Guessing]** How an AppHost gets the provider packages of the areas it declares, by a reference per area or carried by the SDK, is not decided |
| Analyzers under `analyzers/` (`netstandard2.0`, placed and named by `analyzers.md`) | (1) A declaration constructed and never passed to an `Add` verb. (2) The result of `RunAsync` not returned from `Main`. (3) More than one `CreateBuilder` in an AppHost project. (4) Two packages with one section name, reported at the package reference and not at the call site (CS9339). (5) A hand-written call to a factory meant for the generator or a package. (6) The brace rule's sentence where the compiler says only CS0154 or CS9174 | No ids are assigned. Items 1 to 3 are silent today; each is a line that compiles and does nothing |
| Platform packages (`Fabric.Kubernetes`, `Fabric.InProcess`, later Docker) | Each adds its member of `Platforms`, its section on `app`, its own types, its block on every declaration and hatch type it extends, and the type of an output only it has | The Kubernetes stub has eight such block properties. This widens the cross-repository API (§14) |
| The environment document (§4.3, §7.10) | `placement.classes`, `placement.sizes` and `policy.privileged.allow` | Admission refuses a size or a class the environment does not define |

---

## 13. Prerequisites and order

**What you put first on 2026-11-24.** You wrote: "As a side note, defer any decisions. Let's not get ahead of
ourselves before we even have at least a basic provisioning with the ResourceManager and AppHost." In the drawing
below that is steps 1 and 2 with the first provider of step 2a: an AppHost that declares one resource, a local RM
that admits its document, and a driver that brings the resource up. The mapping onto those steps is mine. By §15 the
application PUT waited for the rest of decision 36, on my recommendation. A basic provisioning needs that PUT, so it
is built on that row as I recommended it, which stays **[proposed]** and yours to change in the review of the code.
**[Likely]** The first three that such a build meets are the three your message of that day touched: how a port that
a program binds is mapped, what a provider says at registration about its wait, and what a connection string looks
like. Each can be settled in the review of that code, and none needs a card.

```mermaid
flowchart TB
    P0["0. Removal: clusters C1, C2, C3 and the companions<br/>Database pieces wait for the owner's Database PR"]
    P1["1. Foundations: runtime contract v2, kernel agent,<br/>fabric root, Workloads, Networking, Storage, InProcess"]
    P2["2. RM, local: store, routes, reconciler, reference index,<br/>operations, Sdk.Application, run, emit, what-if"]
    PA["2a. Area resource providers: Web first, then LogSpace,<br/>ConfigurationStore, MessageHub, Rezolvr, VpnGateway;<br/>the Projects generator; placement classes and sizes"]
    P3["3. IdentityHub prerequisites: TLS from a mounted cert,<br/>issuer from PUBLIC_URL, proxy mode, private_key_jwt,<br/>signing key from a secret, the hub's database package,<br/>embedded store built from it, device codes in it"]
    P4["4. Database prerequisites: evidence credentials,<br/>shared-secret authenticator, root.lock, per-database provisioning,<br/>no COHESION_GATEWAY binding, export and import, health 503"]
    P5["5. Platform drivers: thin AOT client, volumes, secrets,<br/>StatefulSet, tasks, NetworkPolicy, namespace per app,<br/>per-resource identities, fault classifier, system driver"]
    P6["6. System layer and stock RM images"]
    P7["7. Composites: tier entries, generated tier programs,<br/>IdentityHub provider Plan, rules R1 to R8;<br/>a hub on a declared database, with the order of decision 47"]
    P8["8. RBAC v1: B2 at depth 0"]
    P9["9. Groups"]
    P0 --> P1 --> P2
    P2 --> P6
    P2 --> PA
    PA --> P6
    P3 --> P6
    P4 --> P3
    P4 --> P7
    P5 --> P6
    P6 --> P7
    P6 --> P8
    P8 --> P9
```

- **[Certain] The critical path runs through IdentityHub and Database.** The RM cannot authenticate anyone off-box
  until phase 3, and phase 3's store needs phase 4. `.claude/rules/general-rules.md:101` freezes `resources/Database/`
  while the owner's Database PR is active, so phase 4 lands in or after that PR.
- **[Likely] The hub's database package is on that path, and a declared database needs four more things** (second
  revision of 2026-11-22; §8, decision 46). The package is phase 3 work that needs phase 4, because it builds on
  `Database.Sql` and `Database.Sql.Schema`. A hub on its private database and the RM's own `identity` root need
  nothing else that is new. A hub on a declared database also needs the Database provider, which was already behind
  phase 4; the order between declared resources in the reconciler (§6.2, decision 47, which you decided on
  2026-11-23), which is phase 2 work; the branch of the hub provider's `Plan` that plans the web tier alone; and the
  hub's check at start. BookStore's identity AppHost declares its database, so the whole example now waits for all
  four. Since 2026-11-23 a fifth thing is known to be missing: the call by which a Database program opens its SQL
  port. You said on 2026-11-24 that the developer writes it in code (§1). The call, how the port is mapped, TLS and
  the credential check are not designed (§8.3; §15, open questions). `users-db` and `orders-db` wait for it too.
- **[Certain] The provider packages come before the example can run (phase 2a).** BookStore declares eight physical
  types. Two were already on the path: Database behind phase 4, IdentityHub in phase 7. Six are new work and none
  exists: Web, LogSpace, ConfigurationStore, MessageHub, Rezolvr and VpnGateway. The smallest thing that runs is one
  web application, after phase 2 plus `Web.ResourceProvider` and the `Projects` generator. The whole example runs
  locally only after phase 7, and its `site-vpn` never runs locally.
- **[Certain] The stock RM image depends on phase 2a.** Providers are compiled into the RM program (§7.1), so phase 6
  ships an image that holds every provider its environments use, and a new provider is a new image.
- **[Likely] The low-level `app.Workloads` section is the bridge.** A program whose area has no provider yet can be
  declared through it. The price is writing its ports, statefulness and mounts by hand, which is what §7.10 set out
  to remove.
- **The roles come in two steps inside phase 8** (§10.6, §10.7). The order is mine. Step 1 is the permissions and
  the predefined roles: `{type}/settings/write` with operable settings, the parts, `Operate` and `PatchesSpec` on
  actions, the role table, `escalate`, `delegate` and the hold's exception. It lets a UI change something for an
  on-call group, which it could not do before. Step 2 is the custom roles you chose: the role table in the store, its
  read routes and `AddRoleDefinition`. The DBA group that grows the volume of `orders-db` waits for step 2. Phase 2a's
  providers do the first work of step 1: each lists its operable settings, its reserved sections, its parts and its
  marked actions and writes out its roles, and until a provider does, its Operator gains nothing. What the two steps
  cost the RM beyond the table, the route and the block of code that your card named: `{type}/settings/write` and
  the parts for each type, the seven permission names of §10.6, seven error codes (`PathNotPermitted`,
  `RoleEscalation`, `RoleNotFound`, `RolePermissionUnknown`, `RolePermissionNotAllowed`, `RoleNameReserved` and
  `RoleNotAssignableHere`) and two new events (`RoleNarrowed` and `RolePermissionSuspended`). The names are mine
  and **[proposed]**. What they do is decided.
- **E2E tests that must exist before phase 6 ships:** an engine starting on a brand-new volume on each platform;
  workloads restarting while the RM is down; install, upgrade, rollback and recover in the weekly workflows (Cluster
  API's experience is that only the bootstrap path ends up tested otherwise).
- **E2E tests that must exist before phase 7 ships, one set for each path of a hub's data.** That is the price your
  card named on 2026-11-22: "Upgrade, backup and restore are tested on two paths." The first set is a hub on its
  private database, embedded and dedicated: an upgrade of the store's revision with its backup, a restore and a
  rollback. The second set is a hub on a declared database: an upgrade of the database's program before the hub's,
  in the order of decision 47, a hub that starts against a database without identity's schema, and a backup. The
  restore of the second set is the Database resource's, and this document names none yet. Until it does, a restore
  there is an export and import by hand, as you decided on 2026-11-22 for the first version (decision card, "Yes,
  ship without it"; §1). That it is the export and import of phase 4, and that the second set tests exactly that,
  are my consequences and **[proposed]**.

---

## 14. The biggest risks of v2

Two risks are new with the revision of 2026-11-18: the third and the fourth. One is new with the revision of
2026-11-19: the fifth. One is new with the second revision of 2026-11-22: the tenth. The others keep their order.

1. **Size.** [Certain] This is a multi-quarter program across three repositories, and its critical path depends on
   areas that are frozen or immature today (§13).
2. **No availability for state.** [Certain] One writer and no replication: every store revision change is an outage
   of its composite, and every RM upgrade or provider addition is control-plane downtime. Applications keep running
   through it only because the agent never gates start.
3. **A provider per area before anything deploys.** [Certain] A predefined workload needs a resource type for every
   area an AppHost declares. Six of BookStore's eight are missing, the repository has eighteen areas, and every RM
   must be compiled with the providers its environment uses. Each provider is small. The risk is the count, the
   coupling to the stock image (decision 6), and the fallback: an area without a provider is declared through the
   low-level `app.Workloads` section, which is the hand-written workload this revision set out to remove. Since
   2026-11-21 each provider must also list its operable settings, its parts and its marked actions and write out its
   roles (§7.1). None has, and a provider's Operator gains nothing until its provider does. It ranks third because it
   is certain and it widens risk 1, and below risk 2 because it endangers a schedule, not data.
4. **Defaults a reader cannot see.** [Likely] The file no longer shows a port, a size, a node pool, a storage class or
   the local instance count (§7.10). Sizes have already changed what BookStore asks for: two resources request more,
   and five gain a request or a limit, which changes how a scheduler treats them. If `emit`, `what-if` and the local
   run do not print every effective value with its source, or if a type's default can change inside one `apiVersion`,
   a deploy changes something no file changed. Your rule of 2026-11-19 makes the second case weigh more: a field the
   document leaves out goes back to its default at every deploy (§6.1), so a default is a value that every deploy
   writes. My recommended answer, [proposed], is that a default is fixed for an `apiVersion` (§11.4, decision 39). It
   ranks fourth because every AppHost is exposed to it and the mitigation is tooling that does not exist yet.
5. **A routine deploy undoes an emergency change.** [Certain] Under your rule of 2026-11-19 a deploy makes every
   resource its document declares exactly what the document says, and it never fails because of a PATCH (§6.1).
   During an incident someone with write sets a kill switch through the API. Or on-call scales up with the `scale`
   action, whose effect a deploy undoes only because decision 38 has that action patch spec: you accepted that on
   2026-11-21. Since decision 41 more people can make such a change: on-call with Operator may set an operable key, so
   more overrides will meet a routine deploy. An unrelated merge runs the pipeline, and the deploy undoes the change
   while the incident is still open. That includes a setting the code never mentions, because a field the document
   leaves out goes back to its default. The pipeline does not stop for it: the pull request's `what-if` ran before the
   override existed. An override on a store tier costs an outage when it is
   made and a second one when the next release undoes it, even a web-only release (risk 2). One kind of change is not
   undone: for a volume that a PATCH grew, the deploy passes, keeps the applied value and flags it (decision 37), and
   my proposal is the same for every other one-way field, [proposed]. What limits the risk is thinner than a refusal.
   You decided on 2026-11-22 that nothing tells whoever makes the change that a deploy will undo it, that nothing
   lists such a change, and that no pipeline has a gate (decision 36, §1). On-call learns that a pull request was
   needed only when the change is gone. A deployer sees a line in `what-if` that the pull request did not write, and
   nothing says where it came from (that the line is printed is [proposed]). What protects such a change from a deploy
   is the hold alone, which you accepted on 2026-11-21 (decision 35): a hold stops the reconcile where it must not
   run, so it protects a change that was applied before the hold was set (§10.5). Beside the hold stands what was
   always true (decisions 35 and 38): a lock or a grant made through the API is not spec, so it outlives every deploy;
   and a type may mark a field as not patchable. In exchange the RM computes no list and keeps no operation for the
   sake of one, the CLI has no gate, and the answers of the API are simpler. What must outlast a deploy has to go into
   the code. It ranks fifth because the mechanism is certain and every application with a pipeline is exposed to it,
   and below risk 4 because only a resource that someone changed through the API is exposed, where risk 4 reaches
   every resource of every AppHost. What it costs depends on the change that is undone. A kill switch undone costs
   whatever it was holding back, from the deploy until someone notices and sets it again. A scale-up undone can cost
   an outage, and on a store tier the undo is a second outage. [proposed] The deploy's operation names in its steps
   each resource it changed, and nothing in it says which change undid a PATCH (decision 36).
6. **Local stops predicting prod as escape hatches grow.** [Likely] A platform's own types, raw manifests and the
   hatch's patches (T2 and T3 in §7.3) are exactly what local cannot run. A local run also shows one instance of
   everything, as it always did, and since §7.10 no line of the file says so. The exclusion report, `what-if` with
   server dry-run as a CI gate, and the `local-prodlike` profile reduce this; they do not remove it. That is the
   price of the large escape hatches you accepted.
7. **Raw tiers can still break invariants.** [Likely] Mechanical protected paths, reserved prefixes, per-resource
   Kubernetes field managers (§7.6) and environment policy cover what Cohesion renders. A CRD object has no semantic
   check until a cluster with that CRD dry-runs it.
8. **A cross-repository API.** [Certain] cohesion-platforms pins one cohesion build, so the fabric contracts and the
   stock RM image couple the two repositories' release trains. The sections surface widens the API: a platform
   package now also ships its section and a block for every declaration and hatch type it extends (§12.4).
9. **Docker's root of trust is the socket.** [Certain] Any Docker driver needs it, and it is root on the host. Docker
   environments are therefore single-tenant by construction.
10. **Two paths for a hub's data.** [Certain] Since your answer of 2026-11-22 a hub runs on its private database or
    on a database the application declares (§8, decision 46). Upgrade, backup and restore have to be built and
    tested on both, which the card said and you accepted. The declared path is the thinner one, in the five ways
    that §0, point 23, lists. Two of the five you accepted the same day: a program your developer wrote holds the
    data, and the first version ships without a restore through the RM. A third, that two programs are deployed in
    order, rests on the rule you decided on 2026-11-23 (decision card, "References set the order"; decision 47). The
    other two are [proposed], with the rules they follow from. That a team cannot change its mind you decided on
    2026-11-22 as well (decision card, "Yes, locked at first deploy"): once deployed, a hub cannot switch between
    the two forms, and to switch, you delete the hub and deploy it again. By my reading its data does not come along
    (§8.13, point 6). [Likely] One path will be used far less than the other, so its faults will be found late. It
    ranks last because it reaches one resource type, and because only a team that chose the declared form meets its
    sharper half. It still belongs on this list, because what it puts at risk is the data that every other
    application's sign-in depends on.

---

## 15. Decisions I need from you

**You approved v2 on 2026-11-24 at 19:02 UTC** ("I'm going ahead and approving the V2 design.", §1), and the build
began. A row below that is open or **[proposed]** is built as proposed and reviewed by you in the code. That is my
reading of "I've answered as many decisions as possible." and it is yours to turn. **Since the morning of that day
none of them waits on you.** You wrote that day: "As a side note, defer any decisions. Let's not get ahead of
ourselves before we even have at least a basic provisioning with the ResourceManager and AppHost." (§1). No decision
card is open, and I post none until the ResourceManager and an AppHost provision something. The rows below keep
their states. "Needs your answer" in a row means that the point is not decided, and no longer that I am asking. The
same holds for "waits for your word" and "waits for an answer" below and in the rest of this document. Five rows and
questions carry your direction of that day, in your words: row 47 twice, and the open questions on the SQL port, on
who may connect, and on the connection secret. The same list in plain words, 61 points with a column for your
answers, is the document [Application Model v2: open points](https://claude.ai/artifact/2LwY9MkkMFB3Teip3cU1m3).

**Later that day you answered 31 of the 61 in that document** (§1, "Your message of 16:03 UTC on 2026-11-24"). The
rows and the questions below that an answer reached say so, each with your words. An answer such as "agree with your
leaning" decides what the point's line in that document said; where a row below says more than the line did, the
rest of the row stays **[proposed]**. You typed these answers, and none of them is a card. In a message of 16:51 UTC
you took two of the 31 back, on `DependsOn` and on the value from before, and told me to make the rename to fabric
resources, which is the one thing built from them so far (§1).

**Before sign-off:**

| # | Decision | State | My recommendation |
| --- | --- | --- | --- |
| 1 | Approve v2 as the direction, which releases the removal inventory | **Decided by you, 2026-11-22** (decision card, "Approve seven, rewrite the store part") | Yes |
| 2 | How the RM is deployed | **Decided by you, 2026-11-22** (decision card, "Approve seven, rewrite the store part") | Ephemeral system mode (§9), no pivot, no resident agent |
| 3 | One RM per environment, on the platform it manages, in a reserved system scope | **Decided by you, 2026-11-22** (decision card, "Approve seven, rewrite the store part") | Yes |
| 4 | Grouping and permissions | **Decided by you, 2026-11-22** (decision card, "Approve seven, rewrite the store part") | B2, shipped at depth 0 first; group depth 3; break-glass through a hold on the resource, which is not a field of spec and which no deploy lifts (§10.5, decision 35). You accepted decision 35 on 2026-11-21, and the hold's exception now needs `private/read` on the held resource (§10.5) |
| 5 | One namespace (Kubernetes) or network (Docker) per application | **Decided by you, 2026-11-22** (decision card, "Approve seven, rewrite the store part") | Yes, accepting that moving a stateful resource between applications is a redeploy |
| 6 | Who builds the RM image | **Decided by you, 2026-11-22** (decision card, "Approve seven, rewrite the store part") | One stock image per platform, built in cohesion-platforms; custom RMs from `Sdk.ResourceManager` |
| 7 | AOT for drivers inside the RM | **Decided by you, 2026-11-22** (decision card, "Approve seven, rewrite the store part") | A thin AOT REST client; `KubernetesClient.Aot` only if it covers server-side apply, Events, TokenReview and Leases |
| 8 | Where the private database's settings live | **Decided by you, 2026-11-22** (decision card, "In the AppHost, on the hub"), in the smaller form of that day | The `Store = new() { … }` block of the hub's declaration in the AppHost, for a hub with no declared database, and not Program.cs. The row does not cover a declared database: its disk, size and backup policy are on its own declaration, and its durability and buffer pool are in its program for now, which is an open question below (§8.6). The card's words: "Durability, memory, size and disk of the hidden database are written in the hub's Store block in the AppHost. A release of the hub's program never restarts the process that holds the data." The second sentence is the reason I gave and no decision of yours, and it is too broad, which is my mistake on the card: it holds only where the private database has a process of its own, and there only for a release that changes nothing but the hub's own code (§8.6). What the answer costs: durability and the buffer pool are written in the AppHost for one form and in a Program.cs for the other. Not chosen: "In the hub's Program.cs". Still **[proposed]**: the spelling of each member, the variables and the type names; that the backup policy and the hatch are written in the same block, which the card did not name; and that `UseSqlDatabase(...)` stays in Program.cs for client-side behaviour (§1) |
| 9 | Who builds the private database's program | **Decided by you, 2026-11-23**, in the smaller form of 2026-11-22 and in two answers: the decision card "SDK builds it at publish", and for the host your message "let's go with Option A" | The SDK builds it when the developer publishes the hub: a small program and a second image, with no application code in it. By my reading the small program is the generated one of §8.9, over a framework-owned entry. Since your answer on the host I count that shape as chosen with it, because my two answers showed you the one-call program before you chose (§1). That is my count and not your words. The card's words: "Publishing a hub also builds a small program and a second image for its hidden database, with no application code in it. Cost: new SDK build machinery and a rewritten rule on generated entry points." What the answer costs: new SDK machinery with a long tail and a second image for each application (§8.13, point 3), and it rewrites a line of `resource-areas.md` and adds two items to `build-system.md`, which no longer wait (§12.2). Not chosen: "Cohesion ships one stock image", which §8.9 keeps as a later step and which is **[proposed]** there, and "Never in a process of its own". **Which host that program is built on you decided the same day: IdentityHub's own small host.** Your words: "Oh I understand now. In that case let's go with Option A." The card's words for that option: "The same small service runs inside the hub or on its own; on its own it adds a TLS listener, a credential check and a health port. Cost: a second host, with its own readiness check and backup." Not chosen: "The Database area's host", the one a declared database runs on, which §8.9 keeps in its table. Still **[proposed]**: every name of the SDK's items, targets, entry and files and of the host's types, the steps of the build, the fingerprint and its labels, the wording of the rewritten rule, how the credential is checked, the routes of the health port, and the commands that the store's program takes beside serving. With a declared database the SDK generates nothing for the database, and the Database project is the program. Whether publishing such a hub still builds the unused second image is an open question below |

You approved rows 1 to 7 on 2026-11-22, as they are written (decision card, "Approve seven, rewrite the store part";
§1). You did not approve rows 8 and 9 with that card. They were "Where store-process settings live" and
"Framework-owned tier entries run through SDK-generated programs", and both said it of the only store there was.
Your direction of the same day gave a hub a second form, a database the application declares, so the two rows are
rewritten above for the private database alone. Row 8 you decided in that form the same evening (decision card, "In
the AppHost, on the hub"; §1). Row 9 you decided on 2026-11-23, in two answers: who builds the program (decision
card, "SDK builds it at publish"; §1) and which host it is built on (your message "let's go with Option A"; §1). So
all nine rows above are decided. The rest of decision 46 waits for your word (below), and so does what is left of
decision 47. Since your answers of 2026-11-24 in the open-points document that is the condition alone: you agreed to
the refusal of a cycle, and that a parameter or a secret of the environment delays nothing (§1).

**What that leaves, in plain words.** Released: the removal of the old application model. On 2026-11-24 you wrote
"As for the old ApplicationModel removal, I had a separate thread do this." On that day it was not on the main
branch (§1). In the new control plane, the PATCH and the hold can be built. Not decided: the rest of decision 36,
which is what the RM stores and says about a deploy. The application PUT, and what `what-if` and a deploy print,
waited for it until 2026-11-24. Since your message of that day the first provisioning builds the PUT on my
recommendation for that row, which stays **[proposed]** (§13). Two things in the removal's commits waited for row 9,
and they wait no longer since your first answer of 2026-11-23: one line of `resource-areas.md` and the two tier
items of `build-system.md`. Able to wait until the type catalog is built: decision 39, which is what "its default"
means. The next paragraph says the same with every decision number.

Approving decisions 1 and 4 does not answer decisions 36 or 39 (below). You answered decisions 35 and 38 on
2026-11-21, the first sentence of decision 36 that evening, and on 2026-11-22 the part of decision 36 that says what
the RM tells whoever changes a resource through the API about a later deploy undoing it, which is nothing. The rest
of decision 36 and decision 39 each wait for an answer of their own. The removal that decision 1 releases depends on
none of decisions 33 to 45: they are about the write path and the access model of the new control plane, which the
removal does not touch. It does not depend on decisions 46 and 47 either. Two things in the removal's commits waited
all the same until you answered row 9 on 2026-11-23: the line of `resource-areas.md` that row 9 rewrites, and the
two tier items of `build-system.md` (§12.2). Both now go with the removal. The stored last deployed document is
decided, so decisions 35, 38, 41, 43 and 44 no longer wait for it, and the PATCH and the hold can be built. Two
things about the application PUT waited in the rest of decision 36 until 2026-11-24, when you agreed to both in the
open-points document: the lease per application and all-or-nothing admission (§1). My recommendation is that nobody
builds the application PUT, or what `what-if` and a deploy print, before the rest of decision 36 is answered. That
recommendation is from before 2026-11-24. It gives way to the first provisioning, which needs the PUT and builds it
on that row as I recommended it (§13). Decision 39 can wait until the type catalog is built.

**Defaults I'll assume unless you object:**

| # | Default |
| --- | --- |
| 10 | The kernel agent replaces every platform instance half and every `Hosting.ApplicationModel`; programs need no opt-in |
| 11 | Restore-based rollback; roll forward by default; one minor version per upgrade; agent protocol N-1. **Agreed by you, 2026-11-24** (open-points document, "agree with assumption"), but for the agent protocol, which that document's line did not name |
| 12 | Cross-application references in local runs use `app.Environment.Application(name, localStandIn: …)` (§11.4, decision 27) |
| 13 | The local RM uses the embedded SQL store; the JSON store is removed. **Agreed by you, 2026-11-24** (open-points document, "agree with assumption") |
| 14 | Escape-hatch policy: emulation only in `local`; raw manifests and patches allowed by default and deniable per environment; T3 kinds allow-listed |
| 15 | Replaced by decision 18: every area ships a resource type, so "composites start with IdentityHub" no longer bounds the provider work. What stands: IdentityHub is the first composite. Since the second revision of 2026-11-22 a hub has a private database by default and runs on a declared one where its declaration names it (decision 46). The RM uses the same store service as a hub's private database, which gets its schema from the hub's database package, with embedded placement fixed in v1 and never a declared database (§8.12) |

**The AppHost surface and the model under it (§7.10, §11.4), revised 2026-11-18.** Decisions 16 to 32 replace
decisions 16 to 25 of the builder surface, which are withdrawn with it.

- **Decision 16 is decided.** You chose sections. It is listed so that the record holds what the panel recommended
  and what the choice costs.
- **Decision 17 is answered, and so is its follow-up.** You answered it on 2026-11-19. Your answer overrules this
  document's two-property reading. Your message joined "virtual" with "one platform only", and this document kept
  them apart. The follow-up asked what the five portable types that run no program are. On 2026-11-24 you asked for
  more context, I gave it in the thread with my recommendation of the name "fabric resources", and later that day
  you answered in the open-points document: "What the recommendation stated" (§1). So the five stay portable and are
  fabric resources, and "virtual" means only a platform's own object. You then wrote in the thread: "Let's go ahead
  with the rename". §7.1, §7.10, `SURFACE.md`, the stubs and the example follow it since that day.
- **Decision 19 has no card any more.** Its card was open from 2026-11-18 and is withdrawn since 2026-11-24, when
  you said to defer any decisions. Your words of that day on it, and what they leave open, are in §1.
- **Decisions 25 and 27 changed the file you chose,** and so did the hatch's name in decision 21. Each closes a
  defect a judge proved. Each is yours to reverse. Decision 26 changed it too, from 2026-11-18 to 2026-11-23, and
  you reversed it on 2026-11-24.
- **Decisions 18, 20 and 23 are agreed, and so is the one namespace of decision 24.** You wrote so in the
  open-points document on 2026-11-24, and each row quotes you (§1).
- **The others are what I'll assume unless you object.** Decision 30 is [proposed]: nothing in this document stated it
  before the surface needed it. Decision 29 was [proposed] for the same reason until 2026-11-21, when you accepted it
  as its row is written (decision card, "Yes: 29, 35 and 38").

| # | Decision | State | My recommendation | Cost |
| --- | --- | --- | --- | --- |
| 16 | The AppHost's shape | **Decided by you, 2026-11-18.** What follows the name: **changed by you twice, 2026-11-24** (messages) | Sections, `app.<Provider>.Add…("name", new() { … })`, and since 2026-11-24 a second overload of every verb that takes a callback, `options => { … }`. Your message of that morning made the argument a callback: "For AppHost switch to functional declaration for providers `app.<Provider>.Add("{name}", options => { });`" Your messages of that afternoon kept both: you sketched "Two overloads" and decided "Okay I like this design! Let's use it." That every declaring verb has both, that the callback overload takes what a type requires as arguments before the callback, the attribute that keeps `new() { … }` unambiguous, and that a map, a list, a tier, the hatch and a platform block keep `new() { … }` in both, is mine and [proposed]. The panel's chair recommended Bicep-like declarations, `Database ordersDb = new(app, "orders-db") { … };`, and you chose the runner-up | Lowest of the four shapes on reading like Bicep, with no resource type name in the file. Last on misuse resistance as delivered; most of that is closed, at the price of decisions 21, 25 and 27. Since the two overloads: every verb has two spellings; a write after `Add` compiles in both and is refused when the AppHost runs; in a callback a member written twice is found the same way; and a callback can decide what it declares (§0, points 24 and 25) |
| 17 | What "virtual" means | **Answered by you, 2026-11-19:** "Virtual resources should come out of the box as platform specific providers". **The follow-up: answered by you, 2026-11-24** (open-points document, "What the recommendation stated") | A virtual resource is a platform's own object, declared through that platform's section (`app.Kubernetes.Add…`) and shipped with the platform's provider, with no extra package. This overrules the two-property reading. The follow-up asked what the five portable types that run no program are (exposure, gateway, egress gateway, egress rule, volume), and your answer is what I recommended: **fabric** resources, portable, spelled as they are now. §7.10, `SURFACE.md`, the stubs and the example say so since 2026-11-24 ("Let's go ahead with the rename") | No spelling changes if the five stay portable. If networking moves into each platform's section instead, an AppHost that targets two platforms writes each route twice or has none in a local run |
| 18 | Every area ships a resource type that predefines its workload | **Agreed by you, 2026-11-24** (open-points document, "Agreed.  Currently we are defining the design so we can begin building out all the missing resources."). Replaces default 15 | Yes | Six provider packages that BookStore needs do not exist, the repository has eighteen areas, and every RM is built with the providers its environment uses |
| 19 | Where size and placement come from | **No card is open:** withdrawn on 2026-11-24, when you said to defer any decisions. That day you wrote "Are you referring to the volume size and node selection? If so, that should be defined in code." Which reading you meant is unanswered (§1). Replaces old decision 25 | The environment: `placement.classes` and `placement.sizes` | Three sizes are coarser than a number: `storefront` and `messages` request more than they did, and five resources gain a request or a limit. An exact request leaves the paved road through the hatch |
| 20 | One instance in process | **Agreed by you, 2026-11-24** (open-points document, "Agreed. That is fine and what I would expect"). Replaces the old per-workload override line | A rule of the in-process platform, printed by every local run | Invisible in the file: `Scale.Between(3, 10)` runs once locally and only the printed run says so. The platform answers a portable field the file does not mention |
| 21 | The hatch | Recommended. **Its name changed from the file you chose (§11.4). Yours to reverse** | One block, `WorkloadHatch`, with three reaches. It cannot change what the type owns | A platform setting on a physical resource is two blocks deep. Every blind reader reached for a raw patch before the typed field, so a patch to a path with a typed field is refused with the field's name |
| 22 | Where access is written | Recommended, as in the file you chose | One resource: inside its declaration (`Lock`, `RoleAssignments`, `AllowBind`). The whole application: `app.Authorization.AddRoleAssignment`. Since 2026-11-21 there is a third place: a role this application defines, `app.Authorization.AddRoleDefinition`, above the declarations that use it (decision 43) | `AllowBind` takes application names as strings, so a typo is found at admission, and the grant is not visible on the `Get` line that depends on it. The role definition is a statement that the file you chose did not have |
| 23 | One-platform resources and the target set | **Agreed by you, 2026-11-24** (open-points document, "Agreed"), for what that document's line named: a platform's own types through the platform's section, and at least one platform. A portable type on one platform and where the target set is written: Recommended, as in the file you chose | `app.Kubernetes.Add<Type>` for the platform's own types, `app.Kubernetes.<Section>.Add` for a portable type on one platform. The target set is written at `CreateBuilder` and needs at least one platform | The two spellings differ by one dot. The closure rule is a compile error for a platform's own types only; for a portable type on one platform it is a throw on the line, and an emit check for the rest |
| 24 | One namespace for the AppHost surface | The root namespace of the provider packages: **named by you, 2026-11-24** (message, "Default Providers packages to the following root namespace `Assimalign.Cohesion.Fabric.Providers`. Probably should make this a rule as well."). That everything an AppHost writes is in one namespace, and that type names carry their area: **agreed by you, 2026-11-24** (open-points document, "Agreed. This is a outcome I expected."). By my reading that covers the application builder, the fabric areas and the platform packages declaring there too | `Assimalign.Cohesion.Fabric.Providers`, to which every package adds its section. Until 2026-11-24 this row proposed `Assimalign.Cohesion.AppHost` | The rule, which you wrote should probably be made, is not written: one more case in `general-rules.md`, and no exception to COHNS001 for a package that pins the namespace (§12.4). Two packages with one type or section name collide with no `using` to separate them |
| 25 | One brace rule | **Changed from the file you chose. Yours to reverse** | After `=`: a value, `new() { … }` or `[ … ]`. A bare `{` never compiles. Since 2026-11-24 the rule holds in both overloads, inside the object and inside the callback | `Settings = new() { … }` where you read `Settings = { … }`. Declarations become write-only, with 59 getters, as counted on 2026-11-18, that exist only to be a compile error. Reversing it brings back two brace rules and the two NullReferenceException outcomes. Since the callback a bare `{` as a statement of a callback is the compiler's syntax error (CS1525, then CS1002) and not the rule's sentence; inside a block it is as before |
| 26 | Where the project is written | **Reversed by you, 2026-11-24** (message: you sketched `app.<Provider>.Add<{Project Typed Parameter}>("", options => { /* callback overload */ });` and decided "Okay I like this design! Let's use it."). That the type argument is on the object overload too: Recommended. [proposed]. In the open-points document you wrote "Agreed" on this point's line, which was written in the morning and still called the project a required property. I counted that word for nothing beyond your decision of 13:19 UTC, and you confirmed it: "Ok understood. Yes keep the new typed argument design." (§1) | The verb's type argument, `app.Web.Add<Projects.BookStore_Orders_Api>("orders-api", …)`, typed by the SDK the project is built with, as in the file you chose. From 2026-11-18 to 2026-11-23 it was a `Project = Projects.X` property, which was my change | A head of up to 92 characters. A missing project is CS0411, which does not say that a project is what is missing, and a project of another area's SDK is CS0311. A type that brings its own image has no type argument. A project is a type: it cannot be kept in a variable, an AppHost project stays a value for `localStandIn:`, and a project type written by hand compiles (§0, point 25) |
| 27 | Stand-ins | **Changed from the file you chose. Yours to reverse** | One per referenced application, required: `localStandIn:` | The application is named twice on the line, by its string and by its AppHost project. A stand-in for one resource has no spelling. A wrong AppHost project still compiles and is found when the local run deploys it |
| 28 | Outputs and roles are typed | Recommended | Outputs are properties of the resource (`ordersDb.ConnectionSecret`); `Output("name")` is the escape for a manifest's outputs. Since 2026-11-21 a custom role is the typed value that `AddRoleDefinition` returns, and a permission is a member of the generated `Permissions.<Area>`, so a misspelled or guarded permission does not compile (decision 43) | A consumer references the provider package of every type it names, another application's included. No string escape is left for a role the package does not type |
| 29 | The application-scope operations role | **Decided by you, 2026-11-21** (decision card, "Yes: 29, 35 and 38") | `Roles.Operator`, predefined. It holds `*/read`, each action a provider marks `Operate = true`, and `*/settings/write`, which reaches operable keys only (decision 41). Sensitive actions stay out (§10.6) | One more predefined role, and what it allows differs by provider, so the role's name does not say what it grants. A provider that marks too much widens the role for everyone who holds it. Every existing assignment of Operator gains a write at the upgrade, on each type whose provider lists an operable key. Without the role, an area's role at application scope grants nothing once every workload is a private child |
| 30 | A privileged physical resource | Recommended. [proposed] | `VpnGateway` is declared through `app.Kubernetes` because the in-process platform cannot run it. The environment's `policy.privileged.allow` names the applications that may deploy one | A different start of the line from every other physical resource. `app.VpnGateway.Add` compiles and throws when it runs. One more policy key in the environment |
| 31 | Third-party providers | Recommended | A vendor adds a section with an extension property (`app.Cache.Add(…)` in the stubs' invented vendor) and verbs to a platform's section (`app.Kubernetes.AddCacheMonitor`) | Two vendors with one section name collide at the call site (CS9339). It needs a naming rule and an analyzer |
| 32 | An exposure, an egress rule, a network policy and a disruption budget each name one resource | Recommended | Yes (`Target`, `From`, `AppliesTo`) | Two programs behind one path are two exposures. [proposed] The resource must be this application's own, which §11.4 lists as an open question |

**The API and the deploy rule (§5.2, §6.1), added 2026-11-19, and the roles (§10.6), added 2026-11-21.** Decisions
33 to 39 were new on 2026-11-19, and decisions 40 to 45, the roles, were added to the same table on 2026-11-21. No
decision from 1 to 39 changes its number; decision 4 changes its break-glass clause.

- **Decisions 33 and 34 are decided.** You decided both on 2026-11-19 (§1). They are listed so that the record holds
  what each costs.
- **Decision 37 is decided.** It was a decision card, and you answered it on 2026-11-19 with "Deploy passes, keeps
  100Gi, flags it". The card asked about a volume. Its row names the two answers you did not choose, each with its
  price, and what stays [proposed] because the card did not ask it, the same answer for every other one-way field
  included.
- **Decisions 35 and 38 are decided as their rows are written.** A decision card of 2026-11-21 asked "Count decisions
  29, 35 and 38 as accepted too, as the roles rest on them?", and you chose "Yes: 29, 35 and 38". The roles design
  changes one clause in each of the three rows, and each row carries the new text and not the old one (§1).
- **Decision 39 and decision 36, but for the parts that this bullet names, are [proposed].** The second card left
  both out. My recommendation of the Azure rule named one thing that decision 36 contained: that `what-if` and the
  deploy list what they undo. Your answer named the Azure rule, so I did not count that as decided. On 2026-11-22
  you decided that nothing lists it as such (below), and whether `what-if` still shows the reset as a line with no
  mark was **[proposed]** until 2026-11-24, when you agreed to it (§1). The two decisions are what decision 34 still
  needs in order to be complete, every part of them that is still open is mine, and each row says what happens if
  you say no. Decisions 35, 38, 41, 43 and 44 read the last deployed document, and keeping that document is the
  first sentence of decision 36. I put that to you as a question on the evening of 2026-11-21, and you answered "Yes
  keep one document." (§1). So that sentence is decided and the five no longer wait for it. A further card of that
  evening asked "Tell whoever changes a resource through the API that a deploy will undo it?", and on 2026-11-22 you
  chose "Tell them nothing" (§1). So that part is decided too: the RM tells that person nothing about a later deploy
  undoing the change, nothing lists such a change, and no pipeline has a gate. The rest of decision 36 stays
  **[proposed]**, and §1 lists it. Among its parts are what `what-if` compares and prints, and what the answer to a
  PATCH says about its cost. On 2026-11-24 you agreed in the open-points document to five parts of the two
  decisions: that `what-if` shows a reset as an ordinary line with no mark, that a default is never written into the
  stored document, all-or-nothing admission, one deploy at a time for an application, and that no deploy is rolled
  back automatically. You also agreed there that the record of a change made through the API keeps the value from
  before, and took that back in the thread the same day, by my reading (§1). So the record says who and when, as
  since 2026-11-22.
- **Decisions 40 to 44 are decided.** Decision 40 is your choice on a decision card of 2026-11-20. Decisions 41 to 44
  rest on your message of 2026-11-21, "I'll go with all the recommendations you suggested". That the message covers
  the five questions, the four smaller defaults and the design itself is my reading, which §1 states once. Each row
  names the answer you did not choose, with what it would change.
- **Decision 45 is [proposed].** It holds the fine print of §10.6 and every name I made up for decisions 41 to 44.
  What the names do is decided. On 2026-11-24 you wrote of the names, in the open-points document: "I'll review it
  on the pull request once implemented." So they stand as written until that pull request.

| # | Decision | State | My recommendation | Cost |
| --- | --- | --- | --- | --- |
| 33 | Where a resource's API lives | **Decided by you, 2026-11-19** | The RM serves every resource's API on its one listener (§5.2). A provider, for a Cohesion type or for a platform's own object such as a Kubernetes NetworkPolicy, ships types and actions, never a web service. The UI you will eventually build is one more client of that route table | The route table is the whole management API, so whatever a UI needs has to be added to it: list routes and a GET of the last deployed document, which decision 38 names since 2026-11-21, write routes for the environment and for authorization entries, both [proposed], and since 2026-11-21 the read routes for role definitions (decision 43). A provider cannot add a route of its own, so what a type offers beyond read, PATCH and delete is an action of the closed catalog |
| 34 | What a deploy does to a change made through the API | **Decided by you, 2026-11-19** ("the Azure rule") | A deploy overrides what was done through a PATCH and never fails because of one. My consequence, not in your words (§1): no field has an owner, so there is no conflict error and nothing to force. A deploy makes each resource the document declares exactly what the document says. A field the document leaves out goes back to its default, even if a PATCH had set it. Between deploys a PATCH holds (§6.1). Your words: "a deployment should override what was done via a PATCH request" and "I think your recommendation on using the Azure rule is the correct one" | A routine deploy undoes an emergency change, a setting the code never mentions included, and the server never refuses because of a PATCH (§14, risk 5). A change that must outlast a deploy has to go into the code. What the rule needs in order to be complete is decisions 35 to 39 |
| 35 | What a deploy leaves alone: holds, API-made authorization entries, approvals, what the RM remembers in status | **Decided by you, 2026-11-21** (decision card, "Yes: 29, 35 and 38") | A deploy writes `spec`. It never writes `metadata.hold`, `metadata.labels` or `status`. It resets spec, and only spec, of the resources its document declares. It creates what the document adds, and it deletes a resource only when the last deployed document declared it and the new one does not. Break-glass is a hold, set by the Sensitive action `pause` with a required expiry. The hold carries the time-boxed exception with it for a holder who still holds `pause` on the held resource and holds `private/read` there, and a holder without `private/read` only stops the reconcile (§10.5; the roles design of 2026-11-21 narrowed this clause, §1). Every authorization entry records its origin, and a deploy creates, changes and removes only the entries its own document declared, a dropped lock excepted, which takes an Owner (§10.6). An action's lasting effect is on the platform, in a record the RM owns (status, or `metadata.hold` for `pause` and `resume`) or in spec, and the catalog says which; an approval is status. `restore` and `rollback-store` are refused unless the composite is held, and a write to a private child answers 404 to a caller without `private/read`. The RM and providers never write the spec of a resource that a document declares: what the RM decides once and must remember is status, so the store tier's placement pin becomes `status.tiers.store.placement` (§8.2) | A `hold` on every resource and an origin on every authorization entry. A held resource runs behind its document until `resume` or the expiry. A lock or a grant made through the API is in no file, and only `Not in code` in `what-if` shows it. A lock that denies write, or a deny, that someone made through the API refuses every deploy that changes the resource it sits on until it is removed, and with it the whole document, because admission is all or nothing, while a deploy that leaves that resource as it is stored is not stopped (§10.6): decision 34 says that a deploy never fails because of a PATCH, and I do not count a lock or a deny as one. Removing or renaming a declaration deletes the resource, and only a declared lock, a reference from another application or a `Retain` volume stands in the way (§6.1). Without this decision the next routine deploy ends a break-glass pause while the holder is still working, and nothing says what a deploy does to a lock or an incident team's grant made in a UI: this document's wording of decision 34, read literally, removes it or fails on it, and the Azure rule you named leaves it alone |
| 36 | What the RM stores and reports about overrides | The first sentence: **Decided by you, 2026-11-21** (message, "Yes keep one document."). What the RM says about a change made through the API: **Decided by you, 2026-11-22** (decision card, "Tell them nothing"). That `what-if` shows the reset of a change made through the API as an ordinary line with no mark: **agreed by you, 2026-11-24** (open-points document, "agree with your recommentation"). That admission is all or nothing, that one deploy runs at a time for an application, and that no deploy is rolled back automatically: **agreed by you, 2026-11-24** (open-points document, "agree with your leaning"). Whether the record of a change made through the API keeps the value from before: you agreed to it in the open-points document on 2026-11-24 and took it back in the thread that day, by my reading (message, "I'm actually still fine with telling them nothing in what actually changed."; §1), so the next cell stands. The rest: Recommended. [proposed] Needs your answer | The RM keeps the last deployed document of each application, as emitted. That sentence is decided. Decided on 2026-11-22: the answer to a change made through the API says nothing about a later deploy undoing it, which holds for the answer to a PATCH, the last line of `cohesion set`, the `whatIf` of a PATCH and an action marked as patching spec; nothing lists such a change; and no pipeline has a gate. I had recommended telling the person and listing what is undone; you chose otherwise, so these proposals of mine are gone or not built: `metadata.overrides` on a resource, the count of overridden resources and the list of resources deleted through the API on the GET of an application, the heading `Overrides undone` in `what-if` and in what `cohesion deploy` prints, `overridesUndone` in a deploy's operation, and `cohesion deploy --fail-on-overrides`. My consequences, not in your words (§1): an override stays a word of this document, a difference between a resource's spec and that document, and the RM does not compute, store, count, list or report one; whoever may read both can compare the GET of the document with the GET of the resource. A PATCH's operation no longer carries `changes`, the paths it changed with their previous values, and no operation is kept until the next deploy for the sake of a list. The notice `Will be created again` is gone: a declared resource that someone deleted through the API is created again and listed as a creation under `Changes from code`. What follows is [proposed]. `what-if` compares the new document with what is stored now, so the reset of a change made through the API is one more line under `Changes from code`, with what applying it costs and with no mark, no author and no time. `what-if` has two headings, `Changes from code` and `Changes from the environment or the type`, and the deploy's operation says the same in its steps. `what-if` shows the value a resource has now only to a caller who may read the resource, and never a secret. The answer to a PATCH says what applying it costs and which applications read an output that changes and, for a one-way field, that the next deploy cannot undo it. Deploying the same document again undoes every override. Admission is all or nothing, and there is no automatic rollback. The application PUT takes a lease per application, and a step that a newer generation overtook ends `Superseded`. Undoing an override passes the same gates as any other change (§6.1, §11.1) | What you decided on 2026-11-22 costs this. On-call learns that a pull request was needed only when the change is gone. What protects a change made through the API from a deploy is the hold alone, beside what was always true: a lock or a grant made through the API is not spec, and a type may mark a field as not patchable. A deploy undoes an override and nothing lists it as one, so nothing keeps the value that was set. In exchange the RM computes no list and keeps no operation for the sake of one, the CLI has no gate, and the answers of the API are simpler. My consequences cost this: who sent the PATCH stays in the operation log, which records the principal of every operation (§5.3), for as long as that operation is kept, so an audit can say who changed a resource and when, and not what the value was before. What the first sentence costs: one stored document per application, to store, migrate and back up. That part is not Azure's: an ordinary Azure deployment compares nothing with an earlier template. What is still proposed costs this: running a pipeline again is not harmless to an override, and a deployer sees a line in `what-if` that the pull request did not write, which looks like every other line and says nothing about where it came from. That part is Azure's as far as spec goes: its what-if compares the template with the live resource and does not say who made a change (§6.1). If you say no to it: `what-if` compares the new document with the last deployed document only and is silent about a reset, so it prints nothing for a resource that the deploy then restarts, while the deploy's operation still names that resource as changed (§1) |
| 37 | A one-way field that a PATCH moved | **Decided by you, 2026-11-19,** for a volume that a PATCH grew: the deploy passes, keeps the applied value and flags it. That the answer covers every one-way field, how a type marks such a field and what the flag is called are [proposed] | You answered the decision card with "Deploy passes, keeps 100Gi, flags it": the deploy passes, the volume stays 100Gi, and the resource and `what-if` show the difference until the AppHost says 100Gi (§6.1 has the case). [proposed], because the card did not ask it: the same answer for every other one-way field, of which this document has one, the store's artifact once its data is upgraded (§8.11); a type marks its one-way fields; spec takes the document's value while the applied value stays; the flag is the condition `AppliedAheadOfCode` with the reason `OneWayField`; `what-if` and the deploy's operation print `Cannot be undone`, and list such an override there only; the flag has no deadline and repeats in every `what-if` and deploy until the code says 100Gi; and a document that itself lowers such a field, with no PATCH involved, is refused at admission with `OneWayFieldLowered` (§6.1) | For such a field what runs stays ahead of the code until someone changes the code, and a condition and one printed line are all that say so. The code can no longer rebuild what runs: a new environment gets 50Gi. Once the code says 100Gi a revert to a commit that says 50Gi is refused whole (§6.1). Every type has to mark its one-way fields. The two answers you did not choose: the deploy fails until the code says 100Gi, which breaks decision 34, because a deploy would then fail over an earlier PATCH, although it is what Azure does with a change a resource cannot take (§6.1); and a one-way field cannot be patched at all, which makes growing a full disk at night a merged pull request and a deploy |
| 38 | What may be patched, created and moved through the API, and by whom | **Decided by you, 2026-11-21** (decision card, "Yes: 29, 35 and 38") | A PATCH is a JSON merge patch of one resource's spec. It is admitted as a PUT of the resource it would produce and honours `If-Match`. It needs `{type}/write` or, for every changed path, a narrower right that covers it: a part, or `{type}/settings/write` at an operable key (decision 41). Every spec field may be patched unless its type marks it as not patchable, and a PATCH of such a field is refused with `FieldNotPatchable`. The `scale` action moves the minimum of a declared range for its caller, inside the range of the last deployed document, and what it leaves is an override; with a fixed count it is refused. In the first version nothing is created through the API inside an application, authorization entries excepted, and no resource moves between applications through the API. The route table is the whole management API, and for a UI it gains list routes, a GET of the last deployed document and `whatIf` of a PATCH (§5.2, §6.1, §10.6) | The open point of 2026-11-19, that no operations role holds write, is closed by operable settings and parts (decision 41): Operator changes operable settings, and a part's holder changes that part (§10.6). The blanket `{type}/settings/write` that I suggested for every key of `spec.settings` is withdrawn, because a setting can be a VPN route. A key nobody listed still waits for a deploy or a person with `write`. The default is open for a holder of `{type}/write`, so a provider that forgets a mark exposes that field to anyone with `{type}/write`. A UI cannot create a resource, which differs from Azure's incremental mode and is closer to a deployment stack (§5.2). Without this decision a PATCH is a way around what admission refuses in a document, and a resource made or moved in a UI is contradicted by the next deploy of each application it touches |
| 39 | Defaults, parameters and the environment's own document under the rule | That a default is never written into the stored document, so that a new default arrives only with a new API version: **agreed by you, 2026-11-24** (open-points document, "agree with your recommentation"). The rest: Recommended. [proposed] Needs your answer | Spec and the last deployed document hold only what was declared. A default is never written into either, a conversion by `migrate` excepted (§9.6), and the effective value is computed and printed with its source. A type's default is fixed for an `apiVersion`, and a new default takes a new `apiVersion`, which only a document emitted at that apiVersion selects: an RM upgrade keeps every effective value (§9.6). That is my recommended answer to the open question of §11.4. For a setting the document leaves out, the default is "the key is absent and the program decides", and removing a live setting is delivered as "unset". A parameter and a secret are stored as references, and a change of the environment's value reconciles its readers at once without touching their spec. The environment's own document follows the same rule, with its own last deployed document. Since your answer of 2026-11-22 the same rule includes saying nothing, by my reading (§1): nothing lists a change made to the environment through the API, and the answer to a PATCH of the environment says nothing about the next `environment apply`. A map the document writes, such as `Settings`, replaces the stored map whole. A local run is a deploy of the application and of each stand-in (§6.1) | A provider cannot change a default without a new `apiVersion`. A deploy with no code change can restart a workload where "unset" is not live. A change of the environment reaches every reader at once, not at each application's next deploy. The environment needs write routes and a permission of its own. If you say no: a deploy of an unchanged document can change a resource because a default moved, and a PATCH of the environment has no rule for when it ends |
| 40 | Who defines roles | **Decided by you, 2026-11-20** (decision card, "New roles under new names") | Nobody redefines a predefined role, and a team writes a named role in its AppHost, based on a predefined one (§10.6, "Custom roles"). The option you chose read: "Operator means one thing everywhere. A team writes a named role in its AppHost, based on a predefined one. Costs a role table, a route and one more block of code." | A role table (`ROLE_DEFINITION`, §5.3), a read route (§5.2) and one more block of code in the AppHost (§11.2), as the card said. Beyond the card: the rules of decisions 41 to 44, because a custom role is the smaller half of what on-call needs (§0, point 14). An application cannot change what Operator means for the people who hold it there. It can only list its own operable settings (decision 41). `ROLES_PROPOSAL.md` holds the comparison with the designs you did not choose |
| 41 | Permissions narrower than `write`: operable settings, parts, and actions that say what they write. Operator changes operable settings (question 1). A declaration may mark its own settings (question 2) | **Decided by you, 2026-11-21** ("all the recommendations", by my reading in §1) | `{type}/write` stays whole. Three narrower rights stand beside it, each closed by default. `{type}/settings/write` admits a PATCH of `spec.settings` at operable keys only, and a key is operable when the type's provider or the resource's declaration lists it. A provider assigns other spec fields to named parts, each a permission of its own. An action lists the spec paths it may write (`PatchesSpec`), and `Operate = true` puts it into the Operator roles. Operator itself holds `*/settings/write`. A PATCH is checked in six steps, and one uncovered path refuses it whole with 403 `PathNotPermitted` (§10.6) | No resource manager I know checks a PATCH key by key inside one field. **[Likely]** Someone has to list the keys, and a key nobody listed waits for a deploy or a person with `write`. Every existing assignment of Operator gains a write at the upgrade, on each type whose provider lists a key. A deploy of orders that lists a new key widens what everyone with Operator on that resource may change, people the access file or a UI gave the role included. The `storage` part has no ceiling but the environment's policy. The other answers: a separate role for settings, which every on-call group then needs beside Operator; and only the provider lists keys, so that an application's own keys, such as `Checkout:*`, always take `write` |
| 42 | The predefined roles: the table of §10.6, with Incident Responder, a provider's Administrator and What-If Reader new | **Decided by you, 2026-11-21**, the same | The twelve rows of §10.6. Owner gains `escalate` and `roleDefinitions/write`. Application Deployer gains `roleDefinitions/write` in its own application. Operator is as decision 29 says. Incident Responder holds `pause` and `resume` on every type. Access Administrator gains `delegate`. What-If Reader holds `environments/whatIf` and nothing else. A provider writes out its Reader, Contributor and Operator, and its Administrator holds the provider's Sensitive actions by name. `Cohesion.Database Operator` does not hold `storage/write`, which is a default you kept | Three more roles to explain. `Cohesion.IdentityHub Operator` loses `actions/*` and keeps the actions marked `Operate`, and `restore` and `rollback-store` become Sensitive. A repair below a composite takes two predefined roles from the access file, Incident Responder and Diagnostics Reader. A DBA group cannot grow a volume with a predefined role: it needs a custom role, which is step 2 (§13). A predefined role still changes at an RM upgrade, when a provider adds a type or marks an action |
| 43 | Custom roles: an AppHost or the access file defines one, it only adds, it follows its base (question 3), and an assignment names it only from the origin that defined it (question 5) | **Decided by you, 2026-11-21**, the same | A role has a name, a description, an optional base (one predefined role) and literal permissions, with no wildcard. It never holds one of the six guarded names, and it holds a Sensitive action only if it names it. Its origin is `document` or `accessFile`, and its home scope is the application or the environment. A document's assignments name that document's roles, the access file's assignments name the file's, and an assignment made through the API names a predefined role. A role's resolved rights are its base, as the running RM build defines it, plus its permissions. The API reads role definitions and defines none. Two defaults you kept: the access file may define roles, and a role may have no base (§10.6, "Custom roles") | A UI hands out predefined roles only, and an AppHost cannot assign a role that the access file defines. A custom role changes at an RM upgrade without its author acting, and the event `RoleExpanded` or `RoleNarrowed` is the only notice. A name that an upgraded RM would check differently is suspended until the next deploy or `access apply`. The other answers: a role copies its base when it is deployed, as Azure and Google Cloud do, so that it goes stale and nothing changes unseen; and a UI may assign an AppHost's role, so that a deploy which changes the role changes every right a UI-made assignment grants |
| 44 | Handing out a right you do not hold: `escalate` and `delegate` (question 4) | **Decided by you, 2026-11-21**, the same | Nobody defines or assigns a role whose resolved rights go beyond their own at that scope (`RoleEscalation`). Two rights lift that. `escalate` lifts both subset rules for one request: only Owner holds it, it counts only where the caller is Owner at the environment's scope, and the request has to ask for it (`--escalate`, `?escalate=true`). `delegate` is Access Administrator's: it lifts the rule at assignment only, and only for Reader, Operator, a provider's Reader and a provider's Operator. A default you kept: an AppHost gives its own on-call `pause` only through a deploy whose sender holds `pause`, or that an Owner of the environment sends with `--escalate` (§10.6) | An Access Administrator can make itself Operator anywhere in its scope, and that Operator changes operable settings. A pipeline that holds neither a Sensitive action nor Owner of the environment cannot hand one out, so the first assignment of Incident Responder or of a provider's Administrator is an Owner's `access apply --escalate`. That no pipeline is Owner at the environment is a convention, which the RM does not enforce. The other answer is Azure's, **[Likely]**: whoever may write assignments may assign any role, which needs neither right and makes every Access Administrator and every Application Deployer as strong as an Owner in its scope |
| 45 | The fine print and the names of decisions 41 to 44 | **[proposed]**. The names you review on the pull request of the implementation (your words of 2026-11-24 in the open-points document, "I'll review it on the pull request once implemented.") | The fine print is the marked block at the end of §10.6: what the generator refuses, a `null` at an operable key, a role that stops resolving, the answers 405, `RoleNotAssignableHere` and `RolePermissionNotAllowed`, the store's key and columns, where a role's events sit, `locks/delete` for lowering a lock, the refused `pause`, and what `what-if --as` answers. The names are the attributes `OperableSetting` and `ResourcePart`, the members `Operate`, `PatchesSpec` and `OperableSettings`, `spec.operableSettings`, the verb `AddRoleDefinition`, `Permissions.<Area>`, every error code and event name, the store's columns, the routes' shapes, the flags `--escalate` and `?escalate=true`, and the role names Incident Responder and `{Namespace} Administrator` | A name that changes later changes the surface, the example and this document together. If you say no to a rule of the fine print, the corner it closes is open again. Two examples: without the `null` rule only a holder of `write` resets an override at an operable key, and without the refused `pause` a caller with no `private/read` can take a hold away from a holder who is repairing a child |

**IdentityHub's database (§8) and the order between declared resources (§6.2), added with the second revision of
2026-11-22.** Decisions 46 and 47 are new. No decision from 1 to 45 changes its number. Rows 8 and 9 change
their text (above), and default 15 changes its last sentence.

- **Decision 46 is decided in part.** A decision card of 2026-11-22 asked "Use both a hidden database and your
  declared database package for IdentityHub?", and you chose "Both, hidden by default" (§1). What the card said is
  decided: both forms exist, a hub with no database declared gets a private one built from your package, declaring a
  database replaces it, and upgrade, backup and restore are tested on two paths. A third card of the same day asked
  "Have your developer write the IdentityHub database project, or have Cohesion ship it?", and you chose "Developer
  writes it" (§1): the developer writes the project of a declared database. A fourth card asked "Ship a hub on a
  declared database before the ResourceManager can restore that database?", and you chose "Yes, ship without it"
  (§1): the declared form ships in the first version, a restore there is an export and import by hand, and a
  destructive schema change is approved in the database program. A fifth card asked "Lock a hub's choice of database
  at its first deploy?", and you chose "Yes, locked at first deploy" (§1): once deployed, a hub cannot switch
  between the hidden and a declared database, even while empty or on a developer's machine, and to switch, you
  delete the hub and deploy it again. A tenth card, of 2026-11-23, asked "Choose who supplies the IdentityHub
  database's name inside the database engine", and you chose "The hub's package supplies it" (§1): the developer's
  line passes no database name, and the hub connects to the name its package fixes. Every name and error code in the
  row, every other spelling and every other rule in it is mine and **[proposed]**, and the row says what happens if
  you say no.
- **Decision 47 is decided for a resource that reads another.** A decision card of 2026-11-23 asked "Choose how the
  RM orders a program and the database it reads", and you chose "References set the order" (§1). What the card said
  is decided: in one application the RM creates or updates a resource once what it reads is Ready, across
  applications your pipeline orders them, and while a resource is not Ready, no change reaches its readers. Nothing
  you had said before asked for the rule. A hub that reads a database the application declares needs it, and so does
  every other resource that reads one. The condition and its reasons, the refusal of a cycle, that a parameter or a
  secret of the environment delays nothing, what a reference orders that only names the resource it acts on, and an
  exemption for a read that a program can run without are not in the card: the row says which of them is
  **[proposed]** and which is open. On 2026-11-24 you answered the fourth in a message, "Yes it should wait", and
  gave a direction on how long a wait lasts (§1).

**Three readings of mine under decision 46 needed a plain yes or no from you before the rest. You answered all three
on 2026-11-22.** Row 46 was written on a yes to each, so no answer changed what the row proposes.

1. **Who writes the program of a declared database: the developer. Decided by you, 2026-11-22** (decision card,
   "Developer writes it"). I had read your sketch as three projects that the developer writes: the hub, a Database
   project whose one line calls the hub's package, and the AppHost. The sketch does not say who writes them, so a
   card asked "Have your developer write the IdentityHub database project, or have Cohesion ship it?". The answer
   you chose reads: "Each application has a Database project whose one line calls the hub's package, as BookStore
   now shows, so a program your developer wrote holds identity's data." So the costs are as §0, point 23, lists
   them. Not chosen: "Cohesion ships it", a ready Database program that Cohesion publishes and an AppHost adds with
   one line; and "Shipped, developer may replace it", the same ready program, in whose place a developer may write a
   project of their own. The answer decides no name and no spelling, and not that BookStore takes the declared form
   (§1). The two programs are still deployed in order, the RM still has no restore for the database, and the same
   people can still reach it.
2. **A hub's form is fixed at its first deploy. Decided by you, 2026-11-22** (decision card, "Yes, locked at first
   deploy"). The card asked "Lock a hub's choice of database at its first deploy?", and the answer you chose reads:
   "Once deployed, a hub cannot switch between the hidden and a declared database, even while empty or on a
   developer's machine. To switch, you delete the hub and deploy it again." Not chosen: "No, switch while still
   empty", which would have needed a way for the RM to know that a store is empty; and "No, switch with its data",
   which would have needed a migration between the two forms. Mine and **[proposed]** around it: the lock holds from
   the moment the hub's database is up with identity's schema in it, a deploy that adds, removes or changes the
   database after that is refused with `PlacementImmutable`, and a hub on a declared database cannot name another
   one either (§8.2; §8.11, rule R2). By my reading a hub that is deleted and comes back in the other form starts
   empty, and other applications that read the hub stand in the way of deleting it (§8.13, point 6). Whether a later
   version gets a move is the first open question of the last list below, and the last three questions of that list
   are about the step the card names.
3. **Until the Database type has a restore and a schema approval, a declared database has neither through the RM,
   and the first version ships so. Decided by you, 2026-11-22** (decision card, "Yes, ship without it"). The card
   asked "Ship a hub on a declared database before the ResourceManager can restore that database?", and the answer
   you chose reads: "The declared form ships in the first version; a restore there is an export and import by hand,
   and a destructive schema change is approved in the database program." Not chosen: "No, wait for restore", by
   which the first version would have shipped the private form only. Mine and **[proposed]** around it: the hub's
   three store actions are refused there (`StoreNotOwned`), and of the earlier card's "Upgrade, backup and restore
   are tested on two paths.", the restore of the second path is tested as that export and import by hand (§13;
   §8.13, point 9). The private database, which has all three actions, stays the default, and a team that needs a
   guarded restore stays on it. The open question below on a database's own `restore` and `approve-schema-change`
   stays open: your answer says that the first version does not wait for it.

| # | Decision | State | My recommendation | Cost |
| --- | --- | --- | --- | --- |
| 46 | IdentityHub's database: a private one by default, and a database the application declares | Both forms, and which one is the default: **Decided by you, 2026-11-22** (decision card, "Both, hidden by default"). That the developer writes the project of a declared database: **Decided by you, 2026-11-22** (decision card, "Developer writes it"). That a hub on a declared database ships in the first version before the RM can restore that database: **Decided by you, 2026-11-22** (decision card, "Yes, ship without it"). That a deployed hub cannot switch between the two forms: **Decided by you, 2026-11-22** (decision card, "Yes, locked at first deploy"). That the developer's line passes no database name and the hub connects to the name its package fixes: **Decided by you, 2026-11-23** (decision card, "The hub's package supplies it"). That a developer's Database project takes the package that holds IdentityHub's schema by an ordinary package reference: **answered by you, 2026-11-24** (open-points document, "Yes, package reference would be the expected design."). Every name, every other spelling, every error code and every other rule: Recommended. [proposed] Needs your answer; the names you review on the pull request of the implementation (open-points document, 2026-11-24, "I'll review it on the pull request once implemented."). Written in §8, mainly §8.1, §8.2, §8.5 and §8.7 | Decided, in the five cards' words: "A hub with no database declared gets a private one built from your package. Declaring a database replaces it. Upgrade, backup and restore are tested on two paths." and "Each application has a Database project whose one line calls the hub's package, as BookStore now shows, so a program your developer wrote holds identity's data." and "The declared form ships in the first version; a restore there is an export and import by hand, and a destructive schema change is approved in the database program." and "Once deployed, a hub cannot switch between the hidden and a declared database, even while empty or on a developer's machine. To switch, you delete the hub and deploy it again." and "The developer's line passes no database name, as in your sketch. The engine's name is not part of this choice. The hub connects to the name its package fixes. Cost: the program does not show it." What follows is [proposed], and §1 lists it as my consequences. One package, `Assimalign.Cohesion.IdentityHub.Sql.Schema`, declares the hub's SQL schema once and ships the extension `engine.AddIdentityHubDatabase()`. A Database program calls it in one line, `builder.AddSql("main", engine => engine.AddIdentityHubDatabase());`, with no database name. Two things in that sentence are yours and not proposed: that the program of a declared database calls the hub's package (decision card, "Developer writes it") and that its line passes no database name (decision card, "The hub's package supplies it"). The names in the line are mine. Three placements read that one schema: `embedded` and `dedicated` are the private database, which keeps its store tier, its generated program (row 9, which you decided on 2026-11-23, its host included), its `Store` block (row 8, which you decided on 2026-11-22 for durability, memory, size and disk) and the rules of §8.11, and `shared` is a declared database. An AppHost chooses a declared database by naming it, `Store = new() { Database = identityDb }`, which lands in `spec.tiers.store.database`, and every other member of that `Store` block is then refused on its line. The placement is recorded at the hub's first deploy, `shared` with the source `AppHost`, and the environment's rule for stateful tiers is not asked. You decided the lock. By my reading it holds from the moment the hub's database is up with identity's schema in it, during its first deploy. From then on a deploy that adds, removes or changes the database is refused with `PlacementImmutable`, which includes naming another database for a hub that already names one. With a declared database the hub's provider plans the web tier only, and the hub reads the database's `connectionSecret` output through a reference. Each hub replica checks at start that the database carries a schema it can serve against, and otherwise reports `SchemaCurrent=False` with the reason `DatabaseSchemaMismatch` and does not serve. The hub's `restore`, `rollback-store` and `approve-schema-change` act on the private database only and are refused with `StoreNotOwned` on a hub that names a database. The RM and the IdentityHub built into it always use the private form (§8.12). `UseSqlDatabase(...)` is the hub's verb that registers the SQL implementation of `IIdentityHubStore`. That another data layer implements that interface in the hub's program is not mine: it is your direction of 2026-11-22 (§1). BookStore's identity AppHost declares its database. That the example takes the declared form and not the default is my choice and not your decision, and its price is the four prerequisites of §13 and no restore of identity's data through the RM | What the five cards cost: two paths to build and test, for upgrade, backup and restore (§14, risk 10); with a declared database a program your developer wrote holds identity's data; the RM has no restore and no schema approval for that database until the Database type has them; a team cannot change form after the hub's first deploy but by deleting the hub and deploying it again; and the program of a declared database does not show the name of the database that it holds. What my part costs (§0, point 23): two programs are deployed in order, by the rule of decision 47, which you decided on 2026-11-23; whoever may operate or delete databases at that scope reaches it unless a lock and role assignments say otherwise; and durability and the buffer pool are in no AppHost. If you say no to refusing another database for a hub that names one: a deploy that points the hub at another database is admitted, and where that database carries identity's schema the hub serves from it, with none of its users. If you say no to refusing the other members beside `Database`: a line such as `Storage = "20Gi"` sets nothing and nobody is told. If you say no to the check at start: a hub deployed against a database without identity's schema fails at its first query and not at start. If you say no to `StoreNotOwned`: the hub's three store actions need an answer for a store the hub does not own, and this document has none |
| 47 | The order in which the RM brings up a resource and what it reads | **Decided by you, 2026-11-23** (decision card, "References set the order"), for a resource that reads another. The refusal of a cycle, and that a parameter or a secret of the environment delays nothing: **agreed by you, 2026-11-24** (open-points document, "agree with your leaning"). The condition and its reasons: Recommended. [proposed] Needs your answer. What a reference orders that only names the resource it acts on: **answered by you, 2026-11-24** (message, "Yes it should wait"): it waits for the program it names. How long a wait lasts: **your direction of 2026-11-24** (message), the resource's provider gives it to the RM at registration (§1). Whether a read that a program can run without should get an exemption, which the card's words do not give: **answered by you, 2026-11-24** (open-points document, "agree with your leaning"), none in the first version. A wait for a resource that nothing is read from: none in the first version, **decided by you, 2026-11-24** (message, "Agreed with your recommendation on `DependsOn`"), which takes back your answer of the same day in the open-points document. Written in §6.2 | Decided, in the card's words: "In one application the RM creates or updates a resource once what it reads is Ready. Across applications your pipeline orders them." No AppHost writes a wait for what a resource reads. What follows is [proposed]. The reconciler takes the order from the reference rows of what a resource reads (§6.2). Until what it reads is Ready the dependent reports `DependenciesReady=False`, within one application and across two. A parameter or a secret of the environment is a reference and not a resource, and delays nothing. Resources of one application that read each other in a circle are refused at admission | What the card costs: "Cost: while a resource is not Ready, no change reaches its readers." A deploy takes as long as its longest chain of reads, and one resource that does not become Ready holds back every resource of its application that reads it, a change to the reader itself included. The RM does not order two applications. Not designed, as the card's reason said: how long a wait lasts, how it ends, and a wait where nothing is read. Not chosen, and designed nowhere: "The developer writes each wait" and "No wait between resources" (§6.2). If you say no to refusing a cycle: a document written by hand in which two new resources read each other is admitted, and by the rule neither is ever created |

**Raised by the reviews of this revision.** Each was a question for the walk through scenarios that you asked for,
not a proposal. On 2026-11-24 you answered fifteen of the sixteen in the open-points document (§1). Each of the
fifteen says so below, with your words, and none of the fifteen is built yet. The one on a declared database's
`approve-schema-change` and `restore` is still open:

- Should a type that holds data be locked against deletion by default, and can an AppHost declare a rename, so that
  a renamed resource is not deleted and created again? **Answered by you, 2026-11-24** (open-points document, "Yes.
  I agree with your leaning."): a type that holds data is locked against deletion by default, and a declared rename
  can wait, so that renaming a database is a delete and a create. No type sets a default lock yet, and nothing says
  who lifts a lock that no declaration wrote. On the rename you wrote the same day, in the thread: "A rename is a
  server level functionality, and if you read the database area design. Server level syntax is not part of the
  design. So this would require a backup, a redeploy of a new instance then a restore" So a database is never
  renamed in place, and the old one is deleted by hand once the new one holds the data (§1).
- How long at most is a PATCH's or a deploy's operation kept? **Answered by you, 2026-11-24** (open-points document,
  "I agree with your lean, but also am curious why this wouldn't be kept indefinitely?"): a number of days for each
  environment, set in the environment's file. On your question: nothing in the design needs an end, and I would let
  the setting say "keep forever" too, which you have not confirmed (§1).
- Should a PATCH's operation keep what it changed, the paths with their previous values, for an audit? Since
  2026-11-22 it keeps neither, so the operation log says who changed a resource and when, and not what the value was
  before (§5.3). **Answered by you, 2026-11-24** (open-points document, "agree with your leaning"): yes, the value
  from before, without secrets. §5.3 does not say so yet. Taken back by you the same day, by my reading of your
  message: "I'm actually still fine with telling them nothing in what actually changed." So the operation keeps
  neither, as since 2026-11-22 (§1).
- Can a pipeline fail on a deploy whose step ended `Held`? **Answered by you, 2026-11-24** (open-points document,
  "agree with your leaning"): yes, as an option of the deploy command. The option has no name yet.
- Who may see and reset one override from a UI without deploying the whole application? Partly answered on
  2026-11-21. A PATCH that sets an operable key to `null` returns the key to what the document says, and it is
  admitted with `{type}/settings/write`, so an Operator may reset another person's override at an operable key
  (**[proposed]**, decision 45; the fine print of §10.6). An override at any other path is reset by a holder of
  `{type}/write` or of the part that covers the path. Who may see an override changed on 2026-11-22: the RM lists
  none, and whoever may read the resource and the last deployed document can compare the two (§6.1). Reading that
  document takes read on every resource it declares (§5.2), so whether someone who may change one resource and no
  more should be able to see what the code says for it stays open. **Answered by you, 2026-11-24** (open-points
  document, "agree with your leaning"): whoever may change one resource may read what the code says for that
  resource. §5.2 has no such read yet.
- Should an assignment be able to carry an end time (`until`)? The first version has none. It needs a rule for what
  ends the right, and that rule is not written. **Answered by you, 2026-11-24** (open-points document, "Not for V1.
  Add a pin in it as a future state feature."): the first version has none, and this bullet is the pin.
- Should an application be able to close the provider's operable keys on its own resource? Today only a deny of
  `settings/write` closes them, and a deny has the scope of the environment or a group (§10.6). **Answered by you,
  2026-11-24** (open-points document, "agree with your leaning"): yes, on the declaration. The member is not
  designed.
- May a holder renew a hold before each expiry, and may any holder of `pause` replace another holder's hold (§10.5)?
  Both are written in §10.5 and both go beyond the row of decision 35, so both stayed **[proposed]** until
  2026-11-24. One case is ruled in the fine print of §10.6: a `pause` by a caller without `private/read` is refused
  while the current holder has the exception. **Answered by you, 2026-11-24** (open-points document, "agree with
  your leaning"): yes to both, as §10.5 writes them.
- Should `delegate` let an Access Administrator add a bind grant through the API? Before 2026-11-21 this document
  had an Access Administrator add one. Under the subset rule at assignment that role cannot: it holds no
  `{type}/bind`, and `delegate` covers four kinds of role, none of which holds `bind`. Today an Owner adds one, or
  an Application Deployer in its own application, which holds `roleAssignments/write` and the type's `bind` there
  (§10.6). **Answered by you, 2026-11-24** (open-points document, "agree with your leaning"): no. An Owner adds one,
  or the application's own deployer, as today.
- On which resource may a custom role be assigned when it names permissions of two areas? §10.6 says that a role of
  one area fits a resource of that area, and a custom role may name permissions of a third party's type and of a web
  application together. No rule says where such a role may be assigned. **Answered by you, 2026-11-24** (open-points
  document, "agree with your leaning"): only at the application or above, never on one resource. §10.6 does not say
  so yet.
- May one `access apply` both give Deny Administrator and write a deny? The sender of the first apply is an Owner,
  who does not hold `denyAssignments/write`, and the file itself gives the role. The example's access file now gives
  the role to its platform group and says to apply twice until this is answered. **Answered by you, 2026-11-24**
  (open-points document, "agree with your leaning"): no. Apply twice, as the example's access file says.
- Does a later `access apply` that leaves an assignment made with `--escalate` unchanged need `--escalate` again?
  §10.6 states the rule for unchanged entries for a deploy only. **Answered by you, 2026-11-24** (open-points
  document, "agree with your leaning"): no, as for a deploy.
- May a PATCH add a key under an operable pattern, such as `Checkout:Paused` under `Checkout:*`, when the last
  deployed document sets no such key? **[Likely]** it may. **Answered by you, 2026-11-24** (open-points document,
  "agree with your leaning"): yes.
- Is an operable key or pattern that matches no setting of the declaration an error? The surface accepts it without
  a message. **Answered by you, 2026-11-24** (open-points document, "agree with your leaning"): a warning when the
  AppHost runs, and no error. The surface prints no warning yet.
- Does a database that an AppHost declares on its own have `approve-schema-change` and `restore`, and which role
  holds them? This document names both as actions of the identity hub only, and no predefined role of
  `Cohesion.Database` holds a Sensitive action. The second revision of 2026-11-22 made the question sharper. A hub
  may now run on such a database, and the hub's own `approve-schema-change`, `restore` and `rollback-store` are then
  refused with `StoreNotOwned` (**[proposed]**, decision 46). Until this is answered, nobody restores identity's
  data on a declared database through the RM, and nobody approves a destructive change of its schema there. You
  decided on 2026-11-22 what stands in until then, and that the first version ships so (decision card, "Yes, ship
  without it"; the third point above row 46).
- Are `--escalate` and the `--as` of `what-if` options of the `cohesion` CLI alone, or also of a compiled AppHost's
  own `deploy` and `what-if`? §11.1 says that the compiled `deploy` takes `--env` only, and the surface follows that
  for both commands. **Answered by you, 2026-11-24** (open-points document, "agree with your leaning"): of the
  `cohesion` CLI alone.

**Raised by the second revision of 2026-11-22, IdentityHub's database.** Each was a question, not a proposal. Since
2026-11-24 four of them are answered: the one on a reference that only names the resource it acts on, in your
message of the morning, and three in the open-points document, on the package, on the exemption and on the order of
a local run. Four more carry your direction of that morning, and one of those four also holds an answer from the
open-points document, on a wait where nothing is read. Each of the eight says so. The others are open; they are the
lines of the open-points document that you are still reviewing:

- Does a later version get a move between a hub's private database and a declared one? The first version has none in
  either direction: you decided on 2026-11-22 that a deployed hub cannot switch, and that to switch, you delete the
  hub and deploy it again (decision card, "Yes, locked at first deploy"; §1). A move would be the future
  `migrate-placement` action, which would have to move data between three placements (§8.11).
- What does an AppHost write for a hub that brings its own data layer, so that no database is laid out for it? There
  is no such word, and none is proposed. A hub whose program registers another implementation of `IIdentityHubStore`
  still gets a private database laid out, which it does not use.
- Where are the durability and the buffer pool of a declared database written? A database declaration has no member
  for either. Today the database's program sets them, and no document shows them. Your answer of 2026-11-22 on row 8
  spoke of the hidden database only.
- May a hub name a database of another application? The surface accepts a database read with `Get`. Its owner would
  grant `bind` as for any other reader, and the RM would order nothing between the two (decision 47). Identity's data
  would then sit in an application of other owners. They could not delete the database while the hub's reference
  stands (409 `ResourceInUse`, §6.1), and everything else that an owner may do to a database they could do to it.
- How is a hub told that its database carries another name inside the engine, and what is the value of the name that
  the package fixes? You decided on 2026-11-23 that the developer's line passes no database name and that the hub
  connects to the name its package fixes (decision card, "The hub's package supplies it"; §1). So the hub and the
  database's program no longer agree on a name by hand. Two things stay open. The value: this document proposes
  `identity` (§8.10), a plain word that a developer's own database in the same engine could already carry, and the
  engine would then refuse the second declaration. And a second hub: one engine cannot hold the databases of two
  hubs under one name, and telling a hub another name, by a member of the hub's `Store` block or inside the
  connection secret, is not designed. The card's reason named that gap: "Not designed in either: telling a hub
  another name, as two hubs' databases in one engine would need." The table of §8.10 has no variable for a
  database's name. The question is wider than the hub: this document does not say how any reader of a Database
  resource learns which database of the engine is its own. The client's connection settings on main have a member
  for it, `DatabaseConnectionSettings.Database`. **[Certain]**
- May two hubs name one database? The surface accepts it. A SQL database holds one schema, so the two hubs would
  share identity's tables.
- Is the hub's check at start required of every data layer? The store design document leaves that open, together
  with whether a store's setup interface is optional. What passes the check is in §8.8.
- Who may connect to the port of a declared database? The private database's SQL port admits only the hub's own web
  pods. A declared database has no network rule in this document at all (§8.7). Your direction of 2026-11-24: "At
  the moment, it should be anyone. This question is to soon to answer. This should also apply for every resource. IF
  each deployment needs an egress and ingress by default, just allow all. However keep a pin in it to revisit
  later." So for now there is no rule, on any declared resource, and this bullet is the pin. With the network open
  the credential check is the only door (the next bullet).
- Who opens the SQL port of a Database program? As §8.3 writes it, the one line of a declared database's program
  declares the database and adds no server, and on main no host adds one. **[Certain]** for main. None of
  BookStore's three Database programs adds one. The program's line can grow a call. The hub's package can add the
  server, which covers a hub's database and no other. Or the Database area's host can add one for every engine of a
  managed program, which it cannot do on main as it stands (§8.3). A fourth answer keeps the call in the program and
  has Cohesion refuse a managed program whose SQL engine has no server, so the gap cannot pass unseen (§8.3).
  Without such a check a program that lacks the call starts, reports itself healthy on main and accepts no
  connection. **[Certain]** read in code for the health check, **[Likely]** for the whole, since nobody has run it.
  Not designed. With it goes what makes that server serve TLS and check the credential that the database hands to
  its readers: on main a server with neither a listener nor an authenticator set is refused outside a managed
  program, and inside one it takes the platform's `sql` endpoint over plain TCP and admits every connection (§8.3).
  Your direction of 2026-11-24: "The developer should open the port on the application side (within code). However,
  the reason I deferred was because I wasn't sure how the port mapping should work. The application code may bind to
  a port, but it doesn't mean it is exposed." So it is the first of the four answers, and the program's line grows a
  call. What your own words leave open is not designed: how the port that a program binds becomes the port its
  resource is reached on, and what exposes it. Still open and mine: whether Cohesion refuses a managed program whose
  engine has no server, and what makes the server serve TLS and check the credential. With "anyone" in the bullet
  above, that check is what stands between a declared database and every program in the cluster.
- What does `BackupBeforeUpgrade` do on a database? BookStore's `identity-db` sets it, and this document does not
  say what the Database provider runs for it, or when (§8.1).
- How does a Database project get the hub's database package? `App.Database` cannot carry a library of the
  IdentityHub area, and a package reference was a guess until you answered (§12.1). On 2026-11-24 you asked what
  "hub's" meant here: it means one IdentityHub resource, and the package is the one that holds IdentityHub's schema.
  My answer in the thread was an ordinary package reference at the Cohesion version. **Answered by you, 2026-11-24**
  (open-points document, "Yes, package reference would be the expected design."; §1).
- What does a database's connection secret hold? This document names the output `connectionSecret` and never its
  content. Your direction of 2026-11-24: "The entire connection string." Its format is not written, nor whether it
  carries the database's name inside the engine, which is how an IdentityHub could be told another name (the
  question above on that name). That a trust anchor arrives with it is a guess (§8.10).
- How long does a step of a deploy's operation wait for a resource that is not Ready and that another one reads, and
  how does that step end (decision 47, §6.2)? And can a resource wait for another that it reads nothing from? No
  member lets it say so. The rule you decided on 2026-11-23 orders what a resource reads, and your answer did not
  decide whether anything else orders (the next question). Bicep has `dependsOn` for that case, beside the order it
  takes from references, and this document designs no such member. The card you answered named all three: "Not
  designed: how long a wait lasts, how it ends, and a wait where nothing is read." Your direction of 2026-11-24 on
  the first of the three: "I think the wait should depend on the resource itself. This metadata should be provided
  to the ResourceManager from the provider itself at registration." What "at registration" is in v2, which has no
  registration at run time, is my reading (§6.2). What that metadata holds and what a step does when the wait runs
  out are not designed. A wait where nothing is read: **decided by you, 2026-11-24**, in two steps. In the
  open-points document you wrote "Yes, we should probably include a `DependsOn(..)` API just to be safe." I answered
  that I would leave it out until a real case shows up, and you wrote in the thread: "Agreed with your
  recommendation on `DependsOn`". So the first version has no such member (§6.2).
- Does a reference that only names the resource it acts on order anything? An exposure, an egress rule, a network
  policy and a disruption budget each name a program (`Target`, `From` and `AppliesTo`, §10.5) and hand nothing to a
  program of their own. Your answer of 2026-11-23 decided the order for what a resource reads, and the card's
  sentence was worded so that it would not decide this case. As §6.2 stood before the card, such a resource waited
  for the program it names, so that in BookStore's orders application `orders-api` was Ready before
  `orders-api-ingress` existed. As §10.5 stands, the driver takes the program's selector from the program's
  `status.outputs.platform`, so it cannot build the policy before those outputs are there. Answered by you on
  2026-11-24: "Yes it should wait" So each of the four waits for the program it names, and the program is up for a
  moment before its policy exists (§6.2).
- Should a read that a program can run without get an exemption from the order? By the card's words it has none
  today: `messages` and `config` read `logs.Url` for telemetry only, so they wait for `logs`, and while `logs` is
  not Ready no change reaches them. No exemption is designed. **Answered by you, 2026-11-24** (open-points document,
  "agree with your leaning"): no exemption in the first version.
- In a local run no pipeline orders the applications. In which order does a local run deploy an application and its
  stand-ins, given that admission requires a referenced resource to exist (§11.3, §11.4, decision 47)? §11.3 says
  that nobody has designed how a stand-in's own stand-ins are deployed. **Answered by you, 2026-11-24** (open-points
  document, "agree with your leaning"): stand-ins first, in the order the AppHost names them. §11.3 does not say so
  yet, and a stand-in's own stand-ins are as open as before.
- Does publishing a hub build the store's image when its AppHost names a database? As §8.9 is written it does:
  Sdk.IdentityHub declares the tier for every hub project, the target runs after each publish of that project, and
  nothing tells it what the AppHost declares. BookStore's hub would then build and push an image that nothing
  deploys, at least once for each Cohesion version and RID. The publish is run by the AppHost's own `deploy`
  (§11.1), which has the document, so `deploy` could leave the tier out for a hub that names a database. That is not
  designed, and a publish of the hub's project outside `deploy` would still build it. §8.8 shows such a hub's
  document with no `spec.artifacts.store`, while step 4 of §8.9 folds the project's `cohesion.artifacts.json` into
  `spec.artifacts`: nothing says that the AppHost leaves the store's entry out. The same holds for a hub on a
  private database that every environment embeds: its image is built and never runs. Your first answer of 2026-11-23
  on row 9, "SDK builds it at publish", raised this.
- What does rule R8 answer when a hub is deleted and comes back in the other form? Your card of 2026-11-22 names
  that step: "To switch, you delete the hub and deploy it again." R8 was written for a composite that comes back as
  it was and adopts its orphaned volume. A hub that had a private database and comes back on a declared one leaves
  an orphaned store volume that nothing plans to adopt. Nothing says whether that orphan stops the deploy with
  `OrphanedChildExists`, which names `cohesion volume delete`, or stays behind with nothing said. A hub that later
  goes back to a private database would meet that older orphan, and R8 as written lets it adopt data from two lives
  ago (§8.11; §8.13, point 6).
- What does that step take where other applications read the hub? The delete is refused while their references stand
  (409 `ResourceInUse`, §6.2), so each reader drops its reference first and declares it again afterwards. BookStore
  has four readers, and its hub also declares a lock, so the delete takes an Owner as well (§10.6). No narrower step
  is designed.
- Does the step the card names work for one hub on a developer's machine? No command of the CLI deletes one
  resource. A local run is a deploy (§11.3), so a run whose AppHost leaves the hub out deletes the local hub (§6.1),
  and the local API takes a DELETE of one resource (§5.2). Whether the next run, which declares the hub in its other
  form, gets past the orphan of the old store is the R8 question above, and stand-ins that read the hub stand in the
  way as they do in any other environment. Until that is answered, deleting `.cohesion/local/` is the only step that
  works for certain (§8.13, point 6; §11.3).

---

## Appendix: what changed from v1

| v1 | v2 |
| --- | --- |
| §2.1 v5 UUID from the path as storage key | Server-assigned UUIDv7 `uid`; path is an address |
| §2.2 `[ref(...)]` strings | Structural `{"$ref": …}` objects, only in typed slots |
| §2.3 the program keeps `AddResource(...).UseInProcess()…` | No opt-in; the kernel agent turns on from the environment |
| §3 RM "only if you want the control plane managed" | The RM never manages itself; the system layer deploys it |
| §4.1 `ReconcileResult` with one error | A list of `FabricFault`s; a pure `Plan` in the contract |
| §4.2 register providers per environment at run time; out-of-process providers later | Providers compiled into the RM program; no runtime registration, no out-of-process providers |
| §4.3 Database emits a child running the consumer's `Orders.Db` program | A composite's store tier runs a framework-owned entry, and where the tier has a process of its own that process runs no consumer code. Since the second revision of 2026-11-22 that store tier is a hub's private database, which in the `embedded` placement is a service inside the hub's own program, and a database that the application declares for a hub runs the consumer's Database program, which calls the hub's package (§8, decision 46) |
| §5.3 JSON file store locally | The same embedded SQL store everywhere |
| §8.1 separate `Workloads.Kubernetes` and `Networking.Kubernetes` packages; instance halves stay | One package set per platform; no instance halves |
| §9 open questions 1 to 3 | Answered: the application is scope and resource (§10.2); managed external databases come later as a platform-native type; one local RM per AppHost run (§11.3) |

The revision of 2026-11-18 (physical and virtual resources, predefined workloads, the sections AppHost) is a change
inside v2, not a change from v1, so it has no row above. It is in §7.10, §11, §12.4, §13, §14 and decisions 16 to 32
of §15. One row reads differently after it. **[Likely]** A `Database` that an AppHost declares on its own names the
consumer's database project, and its provider plans a workload child that runs that project. The row about the store
tier is about a composite, and it stands.

The revision of 2026-11-19 (the RM serves every resource's API, and the deploy rule) is a change inside v2 as well, so
it has no row above either. §6.1 states the rule, the status block at the top of this document lists every section it
changed, and its decisions are 33 to 39 of §15.

The revision of 2026-11-21 (roles: permissions narrower than write, the predefined roles, custom roles and the rules
for handing out rights) is a change inside v2 too, so it has no row above. §10.6 states it, the status block at the
top of this document lists every section it changed, and its decisions are 40 to 45 of §15.

The revision of 2026-11-22 (the RM says nothing to whoever changes a resource through the API about a later deploy
undoing the change, and nothing lists such a change) is a change inside v2 as well, so it has no row above. §6.1
states it, the status block at the top of this document lists every section it changed, and its decision is row 36 of
§15.

The second revision of 2026-11-22 (IdentityHub's database in two forms, a private one by default and one that the
application declares, both built from one hub package) is a change inside v2 too, and it has no row of its own
above. It changes how one row reads, the row about the store tier: that row now speaks of a hub's private database,
and v1's side of it, a database child that runs the consumer's program, is back for a hub whose declaration names a
database. §8 states the design and §6.2 the order between declared resources. The status block at the top of this
document lists every section the revision changed. Its decisions are rows 46 and 47 of §15, with rows 1 to 7, which
you approved that day, and rows 8 and 9, which came back in a smaller form: you decided row 8 that evening and row 9
on 2026-11-23, in two answers. Row 47 you decided on 2026-11-23 as well, for a resource that reads another, and one
more part of row 46 the same day: the hub's package supplies the database's name inside the engine, and the
developer's line passes none.

The two revisions of 2026-11-24 are changes inside v2 as well, and they have no row above. In the morning you
changed what follows the name in an AppHost statement from an object to a callback, and you named the root namespace
of the provider packages. You also gave five answers in words and said to defer every decision until the
ResourceManager and an AppHost provision something. In the afternoon you decided that a provider's `Add` keeps both
forms, an object and a callback, with the project of a program as a type argument, which reverses decision 26. That
every declaring verb has both, and that the type argument is on both, is mine and **[proposed]**. §1 has your words,
§11.4 the two overloads and their price, and §15 the rows and questions that carry your direction. No decision
changed its number, and no card is open.
