// Invented meetings for the notes templates; names, companies and figures are made up. "Template:" names the meeting's template, and
// "N:section=key" tags a row that states point key of that section of the template (see NotesEvaluation.cs for the other tags). The
// development meetings were written before the cues were measured on them; the held-back one only after the cues were fixed.
static class TemplateMeetings
{
    public const string StandUp = """
        Title: Platform stand-up
        Template: stand-up
        Vocabulary: Maya, Jonah, Ines, Sam, Grafana, Terraform
        Languages: en
        Topics: Terraform = Terraform, network; Dashboards = Grafana, dashboards; Migration = migration, database
        Maya: Morning everyone, let's do the round. Jonah, you start. ## S
        Jonah: Yesterday I finished the Terraform module for the staging network. ## N:done=terraform
        Jonah: Today I'll start on the load balancer config. ## A:balancer; owner=Jonah; due=today
        Jonah: I'm blocked on the DNS change, I'm waiting for IT to approve it. ## N:blockers=dns
        Maya: Okay, I'll ping IT after the stand-up. ## A:ping; owner=Maya; due=-
        Maya: Ines?
        Ines: I merged the Grafana dashboards for the payment service. ## N:done=dashboards
        Ines: Next I'm going to set up the alert rules, should be ready by Thursday. ## A:alerts; owner=Ines; due=Thursday | T: Thursday
        Ines: No blockers.
        Maya: Great. Sam?
        Sam: The flaky login test is fixed, it was a timezone issue. ## N:done=flaky-test
        Sam: I still can't run the migration because I don't have access to the production database. ## N:blockers=database
        Maya: Jonah, can you give Sam read access today? ## A:access; owner=Jonah; due=today
        Jonah: Sure, will do. ## A:access
        Sam: Thanks. Then I'll run the migration tomorrow morning. ## A:migration; owner=Sam; due=tomorrow
        Maya: From my side, the release notes are done and the changelog went out. ## N:done=release-notes
        Maya: I'm out on Friday, so Ines runs the stand-up then. ## A:stand-in; owner=Ines; due=Friday | T: Friday
        Ines: Okay, no problem.
        Maya: That's it, thanks everyone. ## S
        """;

    public const string OneToOne = """
        Title: Eins-zu-eins Jana und Felix
        Template: one-to-one
        Vocabulary: Jana, Felix, Kubernetes
        Languages: de
        Topics: Migration = Migration, Kubernetes, Dienste; Weiterbildung = Kurs, Weiterbildung, Schulung; Feedback = Präsentation, Folien, Feedback; Urlaub = Urlaub
        Jana: Hallo Felix, wie geht's dir? ## S
        Felix: Gut, danke. Viel los gerade. ## S
        Jana: Lass uns mit der Kubernetes Migration anfangen. Wie weit bist du?
        Felix: Die Migration läuft, zwei von fünf Diensten sind schon umgezogen. Den Rest schaffen wir im Dezember.
        Jana: Gut. Ich würde gern über deine Weiterbildung sprechen. Du wolltest den Kurs zur Cloud-Architektur machen.
        Felix: Ja, der Kurs kostet 1.200 Euro und dauert drei Tage im Januar.
        Jana: Das passt ins Budget. Dann machen wir das so, du meldest dich an. ## D:kurs
        Felix: Super, ich melde mich diese Woche an. ## A:anmeldung; owner=Felix; due=diese Woche
        Jana: Zum Feedback: deine Präsentation im Team-Meeting war sehr klar.
        Felix: Danke. Bei den Zahlen war ich mir unsicher.
        Jana: Schick mir die Folien, dann schaue ich sie bis Freitag durch. ## A:folien-durchsehen; owner=Jana; due=Freitag | T: Freitag
        Felix: Mach ich, ich schicke sie dir heute noch. ## A:folien-schicken; owner=Felix; due=heute
        Jana: Und dein Urlaub im Februar, ist der schon eingetragen?
        Felix: Noch nicht. Ich trage ihn morgen ins System ein. ## A:urlaub; owner=Felix; due=morgen
        Jana: Gut. Wir bleiben beim zweiwöchigen Rhythmus für unsere Gespräche. ## D:rhythmus
        Felix: Einverstanden. ## D:rhythmus
        Jana: Dann bis in zwei Wochen. ## S
        """;

    public const string DesignReview = """
        Title: Design review sensor gateway
        Template: design-review
        Vocabulary: Leo, Amara, Kenji, MQTT, OTA
        Languages: en
        Topics: Protocol = MQTT, protocol, polling; Updates = OTA, firmware, bootloader; Buffer = buffer, flash, offline
        Leo: Okay, let's go through the gateway design. Three topics today: the protocol, the OTA updates and the local buffer.
        Amara: For the protocol we propose MQTT over TLS instead of plain HTTP polling. ## D:mqtt
        Kenji: Sounds good, polling every second would drain the battery. ## D:mqtt
        Leo: Agreed, MQTT it is. ## D:mqtt
        Kenji: My concern is the broker. If the broker goes down, every gateway loses its uplink at once. ## N:risks=broker
        Amara: We could run two brokers, but that doubles the hosting cost.
        Leo: Do we need a second broker, or is one enough for the pilot? ## Q:second-broker
        Amara: I don't know yet, that depends on the pilot size. Let's decide that next time.
        Leo: Next, the OTA updates. Kenji?
        Kenji: The firmware image is 1.8 megabytes and we download it into the second flash bank.
        Kenji: The risk is a power loss during the swap, which could brick the device. ## N:risks=power-loss
        Amara: The bootloader keeps the old image until the new one boots, so it rolls back.
        Leo: Then we keep the dual-bank layout. ## D:dual-bank
        Kenji: Fine by me. ## D:dual-bank
        Leo: Last topic, the local buffer. How long can a gateway stay offline?
        Amara: With 4 megabytes of flash we buffer about six hours of readings.
        Kenji: I'm worried about flash wear if we write every reading separately. ## N:risks=flash-wear
        Amara: Good point, I'll batch the writes into pages and measure the wear by Friday. ## A:batch; owner=Amara; due=Friday | T: Friday
        Leo: Kenji, can you write the OTA test plan for the power-loss case? ## A:test-plan; owner=Kenji; due=next Tuesday
        Kenji: Sure, I'll have it by next Tuesday. ## A:test-plan | T: Tuesday
        Leo: Is the rotation of the TLS certificates covered anywhere? ## Q:rotation
        Amara: Not yet, we still need to figure that out.
        Leo: Okay. Thanks, everyone. ## S
        """;

    public const string SafetyReview = """
        Title: Safety review infusion pump firmware
        Template: safety-review
        Vocabulary: Dr. Patel, Ruth, Omar, FMEA
        Languages: en
        Topics: Occlusion = occlusion, pressure; Overdose = overdose, rate, bolus; Battery = battery
        Ruth: Let's start the safety review of firmware 2.3. We go through the three FMEA items on the agenda.
        Omar: First item: an occlusion in the line could go undetected, and the patient gets no drug for hours. ## N:hazards=occlusion
        Ruth: What detects it today?
        Omar: The pressure sensor triggers an alarm above 600 millimeters of mercury. ## N:mitigations=pressure-alarm
        Dr. Patel: For neonates that threshold is too high, the line can be blocked long before it trips. ## N:hazards=neonates
        Ruth: Then we add a lower threshold for the neonatal drug library. ## D:neonatal | N:mitigations=neonatal-threshold
        Omar: Agreed. I'll update the risk analysis and the requirements by Wednesday. ## D:neonatal | A:risk-analysis; owner=Omar; due=Wednesday | T: Wednesday
        Ruth: Second item: a software fault could run the motor at the wrong rate and cause an overdose. ## N:hazards=overdose
        Omar: The watchdog compares the motor encoder with the commanded rate and stops the pump on a mismatch. ## N:mitigations=watchdog
        Dr. Patel: How fast does it stop? A bolus of a few seconds can already be dangerous with insulin. ## N:hazards=bolus
        Omar: Within 200 milliseconds, but we have not tested it at the highest rate yet.
        Ruth: Omar, can you run that test on the bench this week? ## A:bench-test; owner=Omar; due=this week
        Omar: Yes, I'll do it this week. ## A:bench-test
        Ruth: Third item, the battery. If the battery runs empty during an infusion, the infusion stops without warning. ## N:hazards=battery
        Omar: There's a low battery alarm 30 minutes before shutdown. ## N:mitigations=battery-alarm
        Dr. Patel: Is 30 minutes enough on a night shift? ## Q:night-shift
        Ruth: Not sure, we need to check that with the nurses.
        Ruth: Someone has to update the instructions for use with the alarm times. ## A:instructions; owner=-; due=- | N:mitigations=instructions
        Dr. Patel: I'll talk to the night nurses on Monday. ## A:nurses; owner=Dr. Patel; due=Monday | T: Monday
        Ruth: Good. That's all for today. ## S
        """;

    // Held back: written after the cues were fixed on the meetings above, and not used to change them.
    // Katrin's question about a deviation alarm is tagged as a hazard of its own since the owner's decision of 2026-11-25, which lists a
    // question about a safeguard as a hazard candidate.
    public const string SafetyReviewGerman = """
        Title: Sicherheitsreview Beatmungsgerät
        Template: safety-review
        Vocabulary: Katrin, Yusuf, Dr. Weber, FMEA
        Languages: de
        Topics: Sauerstoff = Sauerstoff, Sensor; Schlauch = Schlauch, Diskonnektion; Akku = Akku, Stromausfall
        Katrin: Willkommen zum Sicherheitsreview der Version 4.1. Wir haben drei Punkte aus der FMEA.
        Yusuf: Punkt eins: Wenn der Sauerstoffsensor driftet, bekommt der Patient eine falsche Sauerstoffkonzentration. ## N:hazards=sensor-drift
        Dr. Weber: Bei Frühgeborenen ist zu viel Sauerstoff genauso kritisch wie zu wenig. ## N:hazards=premature
        Yusuf: Wir kalibrieren den Sensor beim Einschalten gegen Raumluft und vergleichen ihn alle zehn Minuten mit dem zweiten Sensor. ## N:mitigations=calibration
        Katrin: Reicht das, oder brauchen wir einen Alarm bei einer Abweichung? ## N:hazards=deviation-alarm-question
        Dr. Weber: Ein Alarm bei mehr als fünf Prozent Abweichung wäre sinnvoll. ## N:mitigations=deviation-alarm
        Katrin: Gut, dann nehmen wir den Abweichungsalarm auf. ## D:deviation-alarm | N:mitigations=deviation-alarm
        Yusuf: Ich ergänze die Anforderung und die Risikoanalyse bis Donnerstag. ## A:requirement; owner=Yusuf; due=Donnerstag | T: Donnerstag
        Katrin: Punkt zwei: eine Diskonnektion des Schlauchs. ## N:hazards=disconnection
        Yusuf: Wenn sich der Schlauch löst, fällt der Druck ab und das Gerät alarmiert nach fünfzehn Sekunden. ## N:mitigations=disconnection-alarm
        Dr. Weber: Fünfzehn Sekunden sind bei einem Kind ohne Spontanatmung zu lang. ## N:hazards=alarm-delay
        Katrin: Kannst du prüfen, ob wir die Verzögerung auf fünf Sekunden senken können, Yusuf? ## A:delay; owner=Yusuf; due=-
        Yusuf: Ja, das schaue ich mir an. ## A:delay
        Katrin: Punkt drei, der Akku. Bei einem Stromausfall übernimmt der Akku für mindestens dreißig Minuten. ## N:mitigations=battery
        Dr. Weber: Und wenn der Akku gealtert ist? Dann sind es vielleicht nur zehn Minuten, und das Gerät schaltet sich ab. ## N:hazards=aged-battery
        Yusuf: Das Gerät prüft die Akkukapazität beim Selbsttest jeden Morgen und warnt unter zwanzig Minuten. ## N:mitigations=self-test
        Katrin: Jemand muss die Gebrauchsanweisung um den Akkutest ergänzen. ## A:instructions; owner=-; due=- | N:mitigations=instructions
        Katrin: Gut, das war's für heute. ## S
        """;
}
