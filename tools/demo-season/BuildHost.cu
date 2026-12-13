#include "Sim/Build/Replay.h"
#include "Sim/Build/Team.h"
#include "Sim/Draft/PoolFile.h"
#include "Sim/Draft/Rules.h"
#include "Sim/Host/Json.h"
#include "Sim/Net/Weights.h"
#include "Sim/Player/Weights.h"

#if defined(_WIN32)
#include <fcntl.h>
#include <io.h>
#endif

#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <exception>
#include <filesystem>
#include <iostream>
#include <map>
#include <memory>
#include <random>
#include <string>
#include <vector>

namespace
{
	namespace fs = std::filesystem;

	constexpr const char* JoinCommand = "join";
	constexpr const char* TrunkArgument = "--trunk";
	constexpr const char* HeadArgument = "--head";
	constexpr const char* OutArgument = "--out";
	constexpr const char* LeaguesArgument = "--leagues";
	constexpr const char* LeagueFile = "League.json";
	constexpr int ArgumentPair = 2;

#pragma region Output
	void Reply(const std::string& line)
	{
		std::fwrite(line.data(), 1, line.size(), stdout);
		std::fputc('\n', stdout);
		std::fflush(stdout);
	}

	void ReplyError(const std::string& message)
	{
		Host::Json::Writer out;
		out.BeginObject();
		out.Key("type");
		out.String("error");
		out.Key("message");
		out.String(message);
		out.EndObject();
		Reply(out.Text());
	}

	void ReplyPong()
	{
		Host::Json::Writer out;
		out.BeginObject();
		out.Key("type");
		out.String("pong");
		out.Key("entries");
		out.Int(Sim::Draft::EntryCount);
		out.Key("trainers");
		out.Int(Sim::Player::TrainerCount);
		out.EndObject();
		Reply(out.Text());
	}

	void WriteSet(
		Host::Json::Writer& out,
		const Sim::SetSpec& set
	)
	{
		out.BeginObject();
		out.Key("Species");
		out.Int(set.Species);
		out.Key("Nature");
		out.Int(set.Nature);
		out.Key("Evs");
		out.BeginArray();
		for (int stat = 0; stat < Sim::StatCount; stat++)
			out.Int(set.Evs[stat]);
		out.EndArray();
		out.Key("Moves");
		out.BeginArray();
		for (int move = 0; move < set.MoveCount; move++)
			out.Int(set.Moves[move]);
		out.EndArray();
		out.Key("Status");
		out.Int(set.Status);
		out.Key("Ability");
		out.Int(set.Ability);
		out.Key("Item");
		out.Int(set.Item);
		out.Key("HpType");
		out.Int(set.HpType);
		out.EndObject();
	}
#pragma endregion

#pragma region Join
	bool ReadArguments(
		const int argc,
		char** argv,
		const int first,
		std::map<std::string, std::string>& values
	)
	{
		for (int i = first; i + 1 < argc; i += ArgumentPair)
			values[argv[i]] = argv[i + 1];
		return (argc - first) % ArgumentPair == 0;
	}

	int Join(
		const int argc,
		char** argv
	)
	{
		std::map<std::string, std::string> values;
		if (!ReadArguments(argc, argv, 2, values)
			|| values.count(TrunkArgument) == 0
			|| values.count(HeadArgument) == 0
			|| values.count(OutArgument) == 0)
		{
			std::fprintf(stderr, "usage: BuildHost join --trunk <Trunk.bin> --head <Battler.bin> --out <BattlerFull.bin>\n");
			return EXIT_FAILURE;
		}
		std::vector<float> trunk;
		std::vector<float> head;
		if (!Sim::Player::LoadBattler(values[TrunkArgument], trunk))
		{
			std::fprintf(stderr, "battler trunk not loaded from %s\n", values[TrunkArgument].c_str());
			return EXIT_FAILURE;
		}
		if (!Sim::Player::LoadBattlerHead(values[HeadArgument], head))
		{
			std::fprintf(stderr, "battler head not loaded from %s\n", values[HeadArgument].c_str());
			return EXIT_FAILURE;
		}
		const std::vector<float> joined = Sim::Net::JoinHead(trunk, head);
		if (!Sim::Net::SaveWeights(values[OutArgument], joined))
		{
			std::fprintf(stderr, "weights not written to %s\n", values[OutArgument].c_str());
			return EXIT_FAILURE;
		}
		std::vector<float> check;
		if (!Sim::Net::LoadWeights(values[OutArgument], check)
			|| check.size() != joined.size())
		{
			std::fprintf(stderr, "joined weights at %s do not load back\n", values[OutArgument].c_str());
			return EXIT_FAILURE;
		}
		return EXIT_SUCCESS;
	}
#pragma endregion

#pragma region Build
	struct TrainerBuilder final
	{
		std::vector<float> Weights;
		Sim::Build::Tables Tables;
	};

	class BuildService final
	{
	public:
		bool Load(
			const fs::path& leagues,
			std::string& error
		)
		{
			m_leagues = leagues;
			std::shared_ptr<const Sim::Draft::Pool> pool;
			if (!Sim::Draft::LoadPool(leagues / LeagueFile, pool, error))
				return false;
			Sim::Draft::SetPool(std::move(pool));
			try
			{
				if (!Sim::Player::LoadBuilderTrunk(leagues, m_trunk))
				{
					error = "builder trunk not loaded from " + leagues.string();
					return false;
				}
			}
			catch (const std::exception& thrown)
			{
				error = thrown.what();
				return false;
			}
			return true;
		}

		void Handle(const Host::Json::Value& request)
		{
			const Host::Json::Value* trainer = request.Find("Trainer");
			const Host::Json::Value* roster = request.Find("Roster");
			const Host::Json::Value* foe = request.Find("Foe");
			const Host::Json::Value* seed = request.Find("Seed");
			if (trainer == nullptr
				|| !trainer->IsInteger()
				|| trainer->Integer() < 0
				|| trainer->Integer() >= Sim::Player::TrainerCount)
			{
				ReplyError("build needs a Trainer index");
				return;
			}
			std::vector<std::int16_t> own;
			std::vector<std::int16_t> other;
			if (!ReadEntries(roster, Sim::TeamSize, Sim::Draft::RosterSize, own)
				|| !ReadEntries(foe, 1, Sim::Build::FoeMonSlots, other))
			{
				ReplyError("build needs a Roster of six to ten entry indexes and a Foe of one to " + std::to_string(Sim::Build::FoeMonSlots) + " entry indexes below " + std::to_string(Sim::Draft::EntryCount));
				return;
			}
			std::uint64_t seedValue = 0;
			if (seed != nullptr)
			{
				if (!seed->IsInteger()
					|| seed->Number < 0)
				{
					ReplyError("Seed must be a non-negative integer");
					return;
				}
				seedValue = static_cast<std::uint64_t>(seed->Integer());
			}
			std::string error;
			const TrainerBuilder* builder = Find(static_cast<int>(trainer->Integer()), error);
			if (builder == nullptr)
			{
				ReplyError(error);
				return;
			}
			Sim::Build::Context context;
			Sim::Build::MakeContext(other.data(), static_cast<int>(other.size()), context);
			Sim::SetSpec team[Sim::TeamSize] = {};
			std::vector<Sim::Build::Decision> decisions;
			try
			{
				Sim::Build::RecordSide(builder->Weights, builder->Tables, own.data(), static_cast<int>(own.size()), context, seedValue, static_cast<int>(trainer->Integer()), team, decisions, true);
			}
			catch (const std::exception& thrown)
			{
				ReplyError(thrown.what());
				return;
			}
			Host::Json::Writer out;
			out.BeginObject();
			out.Key("type");
			out.String("team");
			out.Key("Trainer");
			out.Int(trainer->Integer());
			out.Key("Sets");
			out.BeginArray();
			for (const Sim::SetSpec& set : team)
				WriteSet(out, set);
			out.EndArray();
			out.EndObject();
			Reply(out.Text());
		}

	private:
		fs::path m_leagues;
		std::vector<float> m_trunk;
		std::map<int, std::unique_ptr<TrainerBuilder>> m_builders;

		static bool ReadEntries(
			const Host::Json::Value* value,
			const int least,
			const int most,
			std::vector<std::int16_t>& entries
		)
		{
			if (value == nullptr
				|| value->Kind != Host::Json::Type::Array
				|| value->Items.size() < static_cast<std::size_t>(least)
				|| value->Items.size() > static_cast<std::size_t>(most))
				return false;
			for (const Host::Json::Value& item : value->Items)
			{
				if (!item.IsInteger()
					|| item.Integer() < 0
					|| item.Integer() >= Sim::Draft::EntryCount)
					return false;
				entries.push_back(static_cast<std::int16_t>(item.Integer()));
			}
			return true;
		}

		const TrainerBuilder* Find(
			const int trainer,
			std::string& error
		)
		{
			const auto found = m_builders.find(trainer);
			if (found != m_builders.end())
				return found->second.get();
			const fs::path path = Sim::Player::TrainerDir(m_leagues, trainer) / Sim::Player::BuilderFile;
			std::vector<float> head;
			if (!Sim::Player::LoadBuilderHead(path, head))
			{
				error = "builder head not loaded from " + path.string();
				return nullptr;
			}
			std::unique_ptr<TrainerBuilder> built = std::make_unique<TrainerBuilder>();
			built->Weights = Sim::Build::JoinHead(m_trunk, head);
			Sim::Build::MakeTables(built->Weights.data(), built->Tables);
			return m_builders.emplace(trainer, std::move(built)).first->second.get();
		}
	};

	int Serve(
		const int argc,
		char** argv
	)
	{
		std::map<std::string, std::string> values;
		if (!ReadArguments(argc, argv, 1, values)
			|| values.count(LeaguesArgument) == 0)
		{
			std::fprintf(stderr, "usage: BuildHost --leagues <dir with BuilderTrunk.bin and Trainer<N>\\Builder.bin> [--dex <ignored>]\n");
			return EXIT_FAILURE;
		}
		BuildService service;
		std::string error;
		if (!service.Load(values[LeaguesArgument], error))
		{
			std::fprintf(stderr, "%s\n", error.c_str());
			return EXIT_FAILURE;
		}
		std::string line;
		while (std::getline(std::cin, line))
		{
			if (!line.empty()
				&& line.back() == '\r')
				line.pop_back();
			if (line.empty())
				continue;
			Host::Json::Value request;
			if (!Host::Json::Parse(line, request))
			{
				ReplyError("request is not valid JSON");
				continue;
			}
			const Host::Json::Value* command = request.Find("cmd");
			if (command == nullptr
				|| command->Kind != Host::Json::Type::String)
				ReplyError("request needs a cmd");
			else if (command->Text == "quit")
				break;
			else if (command->Text == "ping")
				ReplyPong();
			else if (command->Text == "build")
			{
				try
				{
					service.Handle(request);
				}
				catch (const std::exception& thrown)
				{
					ReplyError(thrown.what());
				}
			}
			else
				ReplyError("unknown cmd " + command->Text);
		}
		return EXIT_SUCCESS;
	}
#pragma endregion
}

int main(
	const int argc,
	char** argv
)
{
#if defined(_WIN32)
	_setmode(_fileno(stdout), _O_BINARY);
	_setmode(_fileno(stdin), _O_BINARY);
#endif
	if (argc > 1
		&& std::strcmp(argv[1], JoinCommand) == 0)
		return Join(argc, argv);
	return Serve(argc, argv);
}
