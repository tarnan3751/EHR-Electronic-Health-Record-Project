-- Hand-written, not generated: how commonly a primary-care clinic picks each of a few hundred reference codes, and the
-- other words clinicians type for them, for the code search (ChartLists.SearchAsync): ehr.clinical_codes.commonness,
-- from 9 (the commonest) down to 1, and search_keys, "; " between them. Every other code is left at 0 and no keys.
-- CURATED, NOT MEASURED: chosen from general clinical knowledge of the commonest outpatient diagnoses, the most
-- prescribed drugs and the commonest recorded allergies. This clinic's data is synthetic, so nothing here is counted
-- from use; change it as a reviewed change, like any reference data. The search's evaluation set
-- (tests/Ehr.Web.Tests/CodeSearchCases.cs) measures what a change does.
-- Applied as ehr_owner after 10-clinical-codes.sql (file-name order, by infra/migrate and tests/Ehr.Testing); safe to
-- run again: it leaves exactly these ranks and keys. It fails when a listed code is missing or a medication's rule
-- matches nothing, so a new release of the codes can't drop one silently.
-- Diagnoses and allergens are listed by code. Medications by rule: a regular expression for the whole name, where
-- {dose} is any strength ("10 MG", "0.09 MG/ACTUAT", "20 MEQ"), so a rule ranks every strength of a plain product and
-- none of its combinations or brands. A name that two rules match takes the higher rank.
BEGIN;
CREATE TEMPORARY TABLE ranked_codes (kind text, system text, code text, commonness smallint, search_keys text) ON COMMIT DROP;
COPY ranked_codes (kind, system, code, commonness, search_keys) FROM stdin;
condition	icd-10-cm	I10	9	htn; high blood pressure; hypertension
condition	icd-10-cm	E11.9	9	dm2; t2dm; dm; diabetes type 2; niddm
condition	icd-10-cm	E78.5	9	hld; dyslipidemia; high cholesterol; lipids
condition	icd-10-cm	E78.00	7	high cholesterol; hypercholesterolemia
condition	icd-10-cm	E78.2	6	mixed dyslipidemia
condition	icd-10-cm	E78.1	4	high triglycerides; hypertriglyceridemia
condition	icd-10-cm	E11.65	7	dm2 uncontrolled; uncontrolled diabetes
condition	icd-10-cm	E11.22	5	diabetic ckd; diabetic nephropathy
condition	icd-10-cm	E11.21	4	diabetic nephropathy
condition	icd-10-cm	E11.40	5	diabetic neuropathy
condition	icd-10-cm	E11.42	5	diabetic neuropathy; diabetic peripheral neuropathy
condition	icd-10-cm	E11.69	4	\N
condition	icd-10-cm	E11.8	3	\N
condition	icd-10-cm	E10.9	5	dm1; t1dm; diabetes type 1
condition	icd-10-cm	R73.03	7	prediabetes; borderline diabetes
condition	icd-10-cm	R73.09	3	\N
condition	icd-10-cm	O24.419	3	gdm
condition	icd-10-cm	J45.909	8	asthma
condition	icd-10-cm	J45.20	6	\N
condition	icd-10-cm	J45.30	5	\N
condition	icd-10-cm	J45.40	5	\N
condition	icd-10-cm	J45.50	3	\N
condition	icd-10-cm	J45.901	5	asthma exacerbation; asthma attack
condition	icd-10-cm	J45.990	3	\N
condition	icd-10-cm	J45.991	3	\N
condition	icd-10-cm	J44.9	8	copd
condition	icd-10-cm	J44.1	6	copd exacerbation; aecopd
condition	icd-10-cm	J43.9	4	\N
condition	icd-10-cm	F32.A	8	depression
condition	icd-10-cm	F32.9	8	mdd; major depression
condition	icd-10-cm	F33.1	5	mdd recurrent
condition	icd-10-cm	F33.9	5	mdd recurrent
condition	icd-10-cm	F32.0	4	\N
condition	icd-10-cm	F32.1	4	\N
condition	icd-10-cm	F41.9	8	anxiety
condition	icd-10-cm	F41.1	8	gad
condition	icd-10-cm	F41.0	5	panic attacks
condition	icd-10-cm	F43.10	5	ptsd
condition	icd-10-cm	F43.23	4	\N
condition	icd-10-cm	F31.9	5	bipolar
condition	icd-10-cm	F90.9	6	adhd
condition	icd-10-cm	F90.2	5	adhd
condition	icd-10-cm	E03.9	8	hypothyroid; underactive thyroid
condition	icd-10-cm	E05.90	4	hyperthyroidism; overactive thyroid
condition	icd-10-cm	E06.3	3	hashimoto thyroiditis
condition	icd-10-cm	E04.1	3	thyroid nodule
condition	icd-10-cm	K21.9	8	gerd; acid reflux; reflux; heartburn
condition	icd-10-cm	K21.00	4	\N
condition	icd-10-cm	N39.0	8	uti; bladder infection
condition	icd-10-cm	J06.9	8	uri; upper respiratory infection; common cold
condition	icd-10-cm	M54.50	8	lbp; back pain; low back pain
condition	icd-10-cm	M54.2	6	neck pain
condition	icd-10-cm	M54.16	4	lumbar radiculopathy
condition	icd-10-cm	M54.17	3	\N
condition	icd-10-cm	M54.30	5	sciatica
condition	icd-10-cm	M19.90	7	oa; djd; osteoarthritis; arthritis
condition	icd-10-cm	M17.9	7	knee oa; osteoarthritis knee
condition	icd-10-cm	M17.0	5	knee oa
condition	icd-10-cm	M17.11	5	knee oa
condition	icd-10-cm	M17.12	5	knee oa
condition	icd-10-cm	E66.9	8	obesity
condition	icd-10-cm	E66.01	6	morbid obesity
condition	icd-10-cm	E66.811	4	\N
condition	icd-10-cm	E66.812	4	\N
condition	icd-10-cm	E66.813	4	\N
condition	icd-10-cm	Z68.41	3	bmi 40
condition	icd-10-cm	I48.91	8	afib; a fib; af; atrial fibrillation
condition	icd-10-cm	I48.0	5	paroxysmal afib
condition	icd-10-cm	I48.20	4	chronic afib
condition	icd-10-cm	I48.21	4	permanent afib
condition	icd-10-cm	I48.19	3	persistent afib
condition	icd-10-cm	I48.92	3	aflutter; atrial flutter
condition	icd-10-cm	N18.9	7	ckd
condition	icd-10-cm	N18.30	7	ckd 3; ckd stage 3
condition	icd-10-cm	N18.31	6	ckd 3a; ckd stage 3a
condition	icd-10-cm	N18.32	6	ckd 3b; ckd stage 3b
condition	icd-10-cm	N18.4	5	ckd 4; ckd stage 4
condition	icd-10-cm	N18.5	3	ckd 5; ckd stage 5
condition	icd-10-cm	N18.6	3	esrd
condition	icd-10-cm	I12.9	5	hypertensive ckd
condition	icd-10-cm	I11.9	4	\N
condition	icd-10-cm	I13.10	3	\N
condition	icd-10-cm	G43.909	7	migraine
condition	icd-10-cm	G43.009	5	\N
condition	icd-10-cm	G43.709	3	chronic migraine
condition	icd-10-cm	G44.209	5	tension headache
condition	icd-10-cm	J30.9	7	allergic rhinitis; seasonal allergies; hay fever
condition	icd-10-cm	J30.1	5	hay fever
condition	icd-10-cm	J30.2	5	seasonal allergies
condition	icd-10-cm	D64.9	7	anemia
condition	icd-10-cm	D50.9	7	iron deficiency; ida
condition	icd-10-cm	E53.8	4	b12 deficiency; vitamin b12 deficiency
condition	icd-10-cm	G47.00	7	insomnia
condition	icd-10-cm	F51.01	5	\N
condition	icd-10-cm	R07.9	7	chest pain; cp
condition	icd-10-cm	R10.9	7	abdominal pain; abd pain
condition	icd-10-cm	R10.84	5	abd pain
condition	icd-10-cm	R10.13	5	epigastric pain
condition	icd-10-cm	R10.11	4	ruq pain
condition	icd-10-cm	R10.31	4	rlq pain
condition	icd-10-cm	R51.9	7	headache
condition	icd-10-cm	R05.9	7	cough
condition	icd-10-cm	R53.83	7	fatigue; tiredness
condition	icd-10-cm	R42	6	dizziness; vertigo; lightheaded
condition	icd-10-cm	R06.02	6	sob; dyspnea
condition	icd-10-cm	R00.2	5	palpitations
condition	icd-10-cm	R00.0	3	tachycardia
condition	icd-10-cm	R11.0	5	nausea
condition	icd-10-cm	R11.2	5	nausea and vomiting
condition	icd-10-cm	K59.00	6	constipation
condition	icd-10-cm	R50.9	5	fever
condition	icd-10-cm	R60.9	5	edema; swelling
condition	icd-10-cm	R60.0	4	\N
condition	icd-10-cm	R31.9	4	hematuria
condition	icd-10-cm	R35.0	3	urinary frequency
condition	icd-10-cm	R63.4	3	weight loss
condition	icd-10-cm	R63.5	3	weight gain
condition	icd-10-cm	R03.0	4	elevated bp
condition	icd-10-cm	E55.9	7	vitamin d deficiency; vit d deficiency; low vitamin d
condition	icd-10-cm	I25.10	7	cad; coronary artery disease; ashd
condition	icd-10-cm	I25.9	3	\N
condition	icd-10-cm	I25.2	4	old mi; history of mi
condition	icd-10-cm	I50.9	7	chf; heart failure; congestive heart failure
condition	icd-10-cm	I50.22	4	hfref
condition	icd-10-cm	I50.32	4	hfpef
condition	icd-10-cm	G47.33	7	osa; sleep apnea
condition	icd-10-cm	N40.0	6	bph; enlarged prostate
condition	icd-10-cm	N40.1	6	bph; enlarged prostate
condition	icd-10-cm	M10.9	6	gout
condition	icd-10-cm	M81.0	6	osteoporosis
condition	icd-10-cm	M79.7	5	fibromyalgia
condition	icd-10-cm	G56.00	4	carpal tunnel; cts
condition	icd-10-cm	G56.01	3	carpal tunnel
condition	icd-10-cm	M25.561	5	knee pain
condition	icd-10-cm	M25.562	5	knee pain
condition	icd-10-cm	M25.569	4	knee pain
condition	icd-10-cm	M25.511	4	shoulder pain
condition	icd-10-cm	M25.512	4	shoulder pain
condition	icd-10-cm	M25.519	3	shoulder pain
condition	icd-10-cm	K58.9	5	ibs; irritable bowel
condition	icd-10-cm	K58.0	3	ibs-d
condition	icd-10-cm	J18.9	6	pneumonia; pna
condition	icd-10-cm	J20.9	6	bronchitis
condition	icd-10-cm	J01.90	6	sinusitis; sinus infection
condition	icd-10-cm	J32.9	4	chronic sinusitis
condition	icd-10-cm	J02.9	6	sore throat; pharyngitis
condition	icd-10-cm	J02.0	5	strep throat; strep
condition	icd-10-cm	H66.90	5	otitis media; ear infection; aom
condition	icd-10-cm	H65.90	3	\N
condition	icd-10-cm	H10.9	5	pink eye; conjunctivitis
condition	icd-10-cm	A09	5	gastroenteritis; stomach flu
condition	icd-10-cm	K29.70	4	gastritis
condition	icd-10-cm	K30	4	dyspepsia; indigestion
condition	icd-10-cm	K57.30	4	diverticulosis
condition	icd-10-cm	K80.20	3	gallstones; cholelithiasis
condition	icd-10-cm	N20.0	4	kidney stone; nephrolithiasis
condition	icd-10-cm	L70.0	5	acne
condition	icd-10-cm	L40.0	4	psoriasis
condition	icd-10-cm	L20.9	5	eczema; atopic dermatitis
condition	icd-10-cm	L30.9	4	eczema; dermatitis
condition	icd-10-cm	B02.9	5	shingles; herpes zoster
condition	icd-10-cm	B35.1	4	onychomycosis; toenail fungus
condition	icd-10-cm	F17.210	6	smoker; smoking; cigarettes
condition	icd-10-cm	Z72.0	5	tobacco use; smoker
condition	icd-10-cm	Z87.891	5	former smoker; history of smoking
condition	icd-10-cm	F10.20	4	alcohol use disorder; alcoholism
condition	icd-10-cm	F03.90	4	dementia
condition	icd-10-cm	G30.9	4	alzheimer
condition	icd-10-cm	G40.909	4	epilepsy; seizure disorder
condition	icd-10-cm	R56.9	4	seizure
condition	icd-10-cm	G62.9	4	peripheral neuropathy; neuropathy
condition	icd-10-cm	I63.9	4	stroke; cva
condition	icd-10-cm	I21.9	4	mi; heart attack; myocardial infarction
condition	icd-10-cm	I21.4	3	nstemi
condition	icd-10-cm	I73.9	4	pvd; pad; peripheral artery disease
condition	icd-10-cm	I87.2	3	venous insufficiency
condition	icd-10-cm	I83.90	3	varicose veins
condition	icd-10-cm	I95.9	3	low blood pressure
condition	icd-10-cm	I49.9	3	arrhythmia
condition	icd-10-cm	I47.10	3	svt
condition	icd-10-cm	E87.6	4	low potassium
condition	icd-10-cm	E83.42	3	low magnesium
condition	icd-10-cm	E28.2	4	pcos
condition	icd-10-cm	N95.1	4	menopause
condition	icd-10-cm	N92.0	3	menorrhagia; heavy periods
condition	icd-10-cm	N39.41	3	urge incontinence
condition	icd-10-cm	R39.15	3	\N
condition	icd-10-cm	Z00.00	7	physical; annual exam; annual physical; wellness visit; well visit; cpe
condition	icd-10-cm	Z00.01	5	physical; annual exam
condition	icd-10-cm	Z23	6	vaccination; immunization; vaccine; flu shot
condition	icd-10-cm	Z71.3	3	dietary counseling
condition	icd-10-cm	Z79.4	5	insulin use; long term insulin
condition	icd-10-cm	Z79.84	5	oral hypoglycemics
condition	icd-10-cm	Z79.01	5	anticoagulants; blood thinner
condition	icd-10-cm	Z79.899	4	\N
allergen	rxnorm	7980	9	pcn; penicillins; penicillin
allergen	rxnorm	7984	8	pcn; penicillins; penicillin
allergen	rxnorm	10180	9	sulfa; sulfa drugs; sulfonamides; bactrim; smx
allergen	rxnorm	10829	5	bactrim; tmp
allergen	rxnorm	723	8	amoxil
allergen	rxnorm	733	5	\N
allergen	rxnorm	2231	7	keflex; cephalosporins
allergen	rxnorm	2193	4	rocephin; cephalosporins
allergen	rxnorm	25037	4	omnicef; cephalosporins
allergen	rxnorm	1191	8	asa
allergen	rxnorm	5640	7	nsaids; motrin; advil
allergen	rxnorm	7258	6	nsaids; aleve
allergen	rxnorm	140587	4	nsaids; celebrex
allergen	rxnorm	3355	3	nsaids; voltaren
allergen	rxnorm	35827	3	nsaids; toradol
allergen	rxnorm	2670	8	\N
allergen	rxnorm	7052	7	\N
allergen	rxnorm	5489	6	vicodin; norco
allergen	rxnorm	7804	6	percocet
allergen	rxnorm	10689	5	ultram
allergen	rxnorm	3423	4	dilaudid
allergen	rxnorm	6754	3	demerol
allergen	rxnorm	4337	3	\N
allergen	rxnorm	4053	6	macrolides
allergen	rxnorm	18631	6	zithromax; z-pak; macrolides
allergen	rxnorm	10395	5	tetracyclines
allergen	rxnorm	3640	5	tetracyclines
allergen	rxnorm	2551	6	fluoroquinolones; quinolones
allergen	rxnorm	82122	5	levaquin; fluoroquinolones; quinolones
allergen	rxnorm	2582	5	\N
allergen	rxnorm	11124	5	\N
allergen	rxnorm	6922	4	flagyl
allergen	rxnorm	7454	4	macrobid
allergen	rxnorm	29046	5	ace inhibitors
allergen	rxnorm	52175	3	\N
allergen	rxnorm	83367	4	statins; lipitor
allergen	rxnorm	36567	4	statins; zocor
allergen	rxnorm	6809	3	\N
allergen	rxnorm	25480	3	neurontin
allergen	rxnorm	2002	3	tegretol
allergen	rxnorm	8183	3	dilantin
allergen	rxnorm	28439	3	lamictal
allergen	rxnorm	519	3	\N
allergen	rxnorm	5224	4	\N
allergen	rxnorm	6387	4	\N
allergen	rxnorm	2358	3	\N
allergen	rxnorm	7299	3	\N
allergen	rxnorm	1291	3	\N
allergen	rxnorm	26225	3	zofran
allergen	rxnorm	8745	3	phenergan
allergen	rxnorm	8704	3	compazine
allergen	rxnorm	5093	3	\N
allergen	rxnorm	5956	6	contrast; iodinated contrast; ct contrast; omnipaque
allergen	rxnorm	27729	5	contrast; iodinated contrast; visipaque
allergen	rxnorm	5966	5	contrast; iodinated contrast; isovue
allergen	rxnorm	84990	3	gadolinium; mri contrast
allergen	rxnorm	5933	6	\N
allergen	unii	QE1QX6B99R	9	peanuts
allergen	unii	2LQ0UUW8IN	9	latex
allergen	rxnorm	892592	6	shellfish
allergen	unii	6T362S6JF6	5	shellfish; lobster
allergen	rxnorm	892610	4	shellfish
allergen	unii	291P45F896	7	eggs
allergen	unii	917J3173FT	7	milk; dairy
allergen	unii	L7HT8F1ZOD	5	soy
allergen	unii	4J2I0SN84Y	5	gluten
allergen	unii	7Y1255HVXR	5	sesame
allergen	unii	1V3SHR7QB7	5	walnut; tree nuts
allergen	unii	3H5U5CX7KO	4	tree nuts
allergen	unii	3Z252A2K9G	4	tree nuts
allergen	unii	F14P91GB5F	3	tree nuts
allergen	unii	6815CPT6ZJ	3	tree nuts
allergen	unii	RPX7J99EXW	4	fish
allergen	unii	4J2TY8Y81V	3	\N
allergen	unii	Z4KHF2C175	2	\N
allergen	unii	76013O881M	6	bee; bee sting; bee venom; honeybee
allergen	rxnorm	285170	3	yellow jacket; wasp
allergen	unii	57L1Z5378K	5	dust mite; dust mites; house dust
allergen	unii	ZDN2AC0L08	5	cat; cats; cat dander
allergen	unii	65M88RW2EG	4	grass pollen; grass; timothy grass
allergen	unii	7OV03QG267	4	\N
\.
CREATE TEMPORARY TABLE ranked_medications (pattern text, commonness smallint, search_keys text) ON COMMIT DROP;
COPY ranked_medications (pattern, commonness, search_keys) FROM stdin;
lisinopril {dose} Oral Tablet	9	\N
atorvastatin {dose} Oral Tablet	9	\N
metformin hydrochloride {dose} Oral Tablet	9	\N
24 HR metformin hydrochloride {dose} Extended Release Oral Tablet	7	metformin er; glucophage xr
amlodipine {dose} Oral Tablet	9	\N
levothyroxine sodium {dose} Oral Tablet	9	\N
levothyroxine sodium {dose} Oral Capsule	5	\N
omeprazole {dose} Delayed Release Oral Capsule	8	\N
([0-9]+ ACTUAT |NDA[0-9]+ [0-9]+ ACTUAT )albuterol {dose} (Metered Dose|Dry Powder) Inhaler	8	albuterol inhaler; rescue inhaler
albuterol {dose} Inhalation Solution	6	albuterol nebulizer
losartan potassium {dose} Oral Tablet	9	\N
sertraline {dose} Oral Tablet	8	\N
gabapentin {dose} Oral (Capsule|Tablet)	8	\N
amoxicillin {dose} Oral (Capsule|Tablet)	8	amoxil
amoxicillin {dose} Oral Suspension	6	amoxil
amoxicillin {dose} / clavulanate {dose} Oral Tablet	7	\N
prednisone {dose} Oral Tablet	8	\N
hydrochlorothiazide {dose} Oral (Tablet|Capsule)	8	hctz
metoprolol tartrate {dose} Oral Tablet	8	\N
24 HR metoprolol succinate {dose} Extended Release Oral Tablet	8	toprol xl; metoprolol er
simvastatin {dose} Oral Tablet	7	\N
rosuvastatin calcium {dose} Oral Tablet	8	\N
escitalopram {dose} Oral Tablet	8	\N
citalopram {dose} Oral Tablet	6	\N
fluoxetine {dose} Oral (Capsule|Tablet)	7	\N
24 HR bupropion hydrochloride {dose} Extended Release Oral Tablet	7	wellbutrin xl
12 HR bupropion hydrochloride {dose} Extended Release Oral Tablet	6	wellbutrin sr
trazodone hydrochloride {dose} Oral Tablet	7	desyrel
furosemide {dose} Oral Tablet	7	\N
pantoprazole {dose} Delayed Release Oral Tablet	8	\N
tamsulosin hydrochloride {dose} Oral Capsule	7	\N
montelukast {dose} Oral Tablet	7	\N
carvedilol {dose} Oral Tablet	7	\N
clopidogrel {dose} Oral Tablet	7	\N
apixaban {dose} Oral Tablet	7	\N
rivaroxaban {dose} Oral Tablet	6	\N
warfarin sodium {dose} Oral Tablet	6	coumadin
meloxicam {dose} Oral Tablet	7	\N
cyclobenzaprine hydrochloride {dose} Oral Tablet	7	flexeril
ibuprofen {dose} Oral Tablet	7	\N
acetaminophen {dose} Oral Tablet	7	apap
naproxen {dose} Oral Tablet	5	\N
azithromycin {dose} Oral Tablet	7	z-pak
cephalexin {dose} Oral Capsule	7	keflex
doxycycline hyclate {dose} Oral (Capsule|Tablet)	6	\N
ciprofloxacin {dose} Oral Tablet	6	\N
sulfamethoxazole {dose} / trimethoprim {dose} Oral Tablet	6	smx tmp
nitrofurantoin, macrocrystals {dose} Oral Capsule	5	\N
fluticasone propionate {dose} Metered Dose Nasal Spray	7	\N
cetirizine hydrochloride {dose} Oral Tablet	6	\N
loratadine {dose} Oral Tablet	5	\N
insulin glargine {dose} Injectable Solution	6	basal insulin
[0-9.]+ ML insulin glargine {dose} Pen Injector	6	basal insulin
[0-9.]+ ML semaglutide {dose} Pen Injector	6	\N
semaglutide {dose} Oral Tablet	5	\N
empagliflozin {dose} Oral Tablet	6	\N
spironolactone {dose} Oral Tablet	6	\N
potassium chloride {dose} Extended Release Oral Tablet	6	k-dur
allopurinol {dose} Oral Tablet	6	\N
duloxetine {dose} Delayed Release Oral Capsule	6	\N
24 HR venlafaxine {dose} Extended Release Oral Capsule	5	effexor xr
tramadol hydrochloride {dose} Oral Tablet	6	\N
glipizide {dose} Oral Tablet	6	\N
cholecalciferol {dose} Oral (Capsule|Tablet)	6	vitamin d; vitamin d3
pravastatin sodium {dose} Oral Tablet	6	\N
buspirone hydrochloride {dose} Oral Tablet	6	\N
hydroxyzine hydrochloride {dose} Oral Tablet	5	atarax
famotidine {dose} Oral Tablet	5	\N
ondansetron {dose} (Disintegrating )?Oral Tablet	5	zofran
valsartan {dose} Oral Tablet	5	\N
atenolol {dose} Oral Tablet	6	\N
alprazolam {dose} Oral Tablet	5	\N
clonazepam {dose} Oral Tablet	5	\N
lorazepam {dose} Oral Tablet	5	\N
zolpidem tartrate {dose} Oral Tablet	5	\N
quetiapine {dose} Oral Tablet	5	\N
topiramate {dose} Oral Tablet	5	\N
propranolol hydrochloride {dose} Oral Tablet	5	\N
glimepiride {dose} Oral Tablet	5	amaryl
sitagliptin {dose} Oral Tablet	5	\N
finasteride {dose} Oral Tablet	5	\N
benzonatate {dose} Oral Capsule	5	\N
valacyclovir {dose} Oral Tablet	5	\N
fluconazole {dose} Oral Tablet	5	\N
metronidazole {dose} Oral Tablet	5	\N
methylprednisolone {dose} Oral Tablet	4	\N
amitriptyline hydrochloride {dose} Oral Tablet	4	\N
paroxetine hydrochloride {dose} Oral Tablet	4	\N
mirtazapine {dose} Oral Tablet	4	\N
clonidine hydrochloride {dose} Oral Tablet	4	\N
hydralazine hydrochloride {dose} Oral Tablet	4	\N
tizanidine {dose} Oral Tablet	4	\N
folic acid {dose} Oral Tablet	4	\N
\.
-- A medication's rule as a pattern for the whole name, and the first word of four letters or more that it holds: a
-- name is tried against the pattern only when it holds that word, which spares trying a hundred patterns on every name.
ALTER TABLE ranked_medications ADD word text;
UPDATE ranked_medications SET pattern = '^' || replace(pattern, '{dose}', '[0-9.]+ (MG|MCG|MEQ|UNT)(/(ML|ACTUAT|MG))?') || '$',
    word = substring(pattern FROM '[a-z]{4,}');
CREATE TEMPORARY TABLE ranked_medication_names ON COMMIT DROP AS
SELECT c.kind, c.system, c.code, r.pattern, r.commonness, r.search_keys
FROM ehr.clinical_codes c JOIN ranked_medications r ON c.kind = 'medication' AND strpos(c.display, r.word) > 0;
DELETE FROM ranked_medication_names n WHERE NOT EXISTS (
    SELECT 1 FROM ehr.clinical_codes c WHERE c.kind = n.kind AND c.system = n.system AND c.code = n.code AND c.display ~ n.pattern);
DO $$
DECLARE
    missing text;
BEGIN
    SELECT string_agg(r.kind || ' ' || r.code, ', ') INTO missing FROM ranked_codes r
    WHERE NOT EXISTS (SELECT 1 FROM ehr.clinical_codes c WHERE c.kind = r.kind AND c.system = r.system AND c.code = r.code);
    IF missing IS NOT NULL THEN
        RAISE EXCEPTION 'Ranked codes not in ehr.clinical_codes: %', missing;
    END IF;
    SELECT string_agg(r.pattern, ', ') INTO missing FROM ranked_medications r
    WHERE r.word IS NULL OR NOT EXISTS (SELECT 1 FROM ranked_medication_names n WHERE n.pattern = r.pattern);
    IF missing IS NOT NULL THEN
        RAISE EXCEPTION 'Medication rules that match no name: %', missing;
    END IF;
END
$$;
CREATE TEMPORARY TABLE ranks ON COMMIT DROP AS
SELECT kind, system, code, commonness, coalesce(search_keys, '') AS search_keys FROM ranked_codes
UNION ALL
(SELECT DISTINCT ON (code) kind, system, code, commonness, coalesce(search_keys, '') FROM ranked_medication_names
ORDER BY code, commonness DESC);
UPDATE ehr.clinical_codes c SET commonness = 0, search_keys = ''
WHERE (c.commonness, c.search_keys) <> (0, '')
    AND NOT EXISTS (SELECT 1 FROM ranks r WHERE r.kind = c.kind AND r.system = c.system AND r.code = c.code);
UPDATE ehr.clinical_codes c SET commonness = r.commonness, search_keys = r.search_keys
FROM ranks r
WHERE r.kind = c.kind AND r.system = c.system AND r.code = c.code
    AND (c.commonness, c.search_keys) IS DISTINCT FROM (r.commonness, r.search_keys);
COMMIT;
-- Fresh statistics, so the planner knows the ranked codes are a few hundred (ix_clinical_codes_kind_commonness) and
-- reads them through that index, not with a parallel scan whose start alone costs more than the search.
ANALYZE ehr.clinical_codes;
